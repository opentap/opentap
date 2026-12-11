using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using OpenTap.Hosting;

namespace OpenTap;

/// <summary>Owns an initialized private engine and manufactures lifetime-aware delegates.
/// Arguments and results pass by reference; use explicit adapters for serialization-based marshalling.</summary>
public sealed class ApplicationHostContext : IDisposable
{
    OpenTapLoadContext context;
    Action shutdown;
    readonly object sync = new();
    readonly List<Binding> bindings = new();
    readonly Dictionary<int, int> callers = new();
    int active;
    bool disposed;
    bool cleanupComplete;
    int disposingThread;

    internal ApplicationHostContext(OpenTapLoadContext context) => this.context = context;
    internal void SetShutdown(Action action) => shutdown = action;

    /// <summary>Inspects a single static method call without executing or compiling the supplied expression.
    /// Parameters must be forwarded directly, in order; captured values and generic methods are unsupported.</summary>
    public TDelegate CreateDelegate<TDelegate>(Expression<TDelegate> expression) where TDelegate : Delegate
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (expression.Body is not MethodCallExpression call || call.Object != null || call.Method.IsGenericMethod ||
            call.Arguments.Count != expression.Parameters.Count ||
            call.Arguments.Where((a, i) => a != expression.Parameters[i]).Any())
            throw new ArgumentException("Use a single non-generic static method call with lambda parameters forwarded directly in order.", nameof(expression));
        var method = call.Method;
        var signature = typeof(TDelegate).GetMethod("Invoke");
        if (method.ReturnType != signature.ReturnType ||
            !method.GetParameters().Select(p => p.ParameterType).SequenceEqual(signature.GetParameters().Select(p => p.ParameterType)))
            throw new ArgumentException("The expression must select a method with exactly the delegate signature.", nameof(expression));
        if (method.DeclaringType.IsGenericType || string.IsNullOrEmpty(method.DeclaringType.Assembly.Location))
            throw new NotSupportedException("The target must be declared on a non-generic type in a file-backed assembly.");
        return CreateDelegate<TDelegate>(method.DeclaringType.Assembly.Location, method.DeclaringType.FullName, method.Name);
    }

    // These overloads allow ordinary lambda return-type inference, e.g. CreateDelegate(() => Entry.Run()).
    public Action CreateDelegate(Expression<Action> expression) => CreateDelegate<Action>(expression);
    public Action<T> CreateDelegate<T>(Expression<Action<T>> expression) => CreateDelegate<Action<T>>(expression);
    public Func<TResult> CreateDelegate<TResult>(Expression<Func<TResult>> expression) => CreateDelegate<Func<TResult>>(expression);
    public Func<T, TResult> CreateDelegate<T, TResult>(Expression<Func<T, TResult>> expression) => CreateDelegate<Func<T, TResult>>(expression);
    public Action<T1, T2> CreateDelegate<T1, T2>(Expression<Action<T1, T2>> expression) => CreateDelegate<Action<T1, T2>>(expression);
    public Func<T1, T2, TResult> CreateDelegate<T1, T2, TResult>(Expression<Func<T1, T2, TResult>> expression) => CreateDelegate<Func<T1, T2, TResult>>(expression);

    /// <summary>Binds a public or internal static method in a file-backed assembly loaded into this context.
    /// Signature types must be shared with the caller. Async and by-reference signatures are unsupported.</summary>
    public TDelegate CreateDelegate<TDelegate>(string assemblyPath, string typeName, string methodName) where TDelegate : Delegate
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(typeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodName);
        var invoke = typeof(TDelegate).GetMethod("Invoke");
        var signature = invoke.GetParameters().Select(p => p.ParameterType).ToArray();
        if (signature.Any(t => t.IsByRef || t.IsPointer) || invoke.ReturnType.IsByRef || invoke.ReturnType.IsPointer ||
            typeof(System.Threading.Tasks.Task).IsAssignableFrom(invoke.ReturnType) ||
            invoke.ReturnType == typeof(System.Threading.Tasks.ValueTask) ||
            (invoke.ReturnType.IsGenericType && invoke.ReturnType.GetGenericTypeDefinition() == typeof(System.Threading.Tasks.ValueTask<>)))
            throw new NotSupportedException("Only synchronous delegates without by-reference or pointer parameters/results are supported.");
        Binding binding;
        lock (sync)
        {
            ThrowIfDisposed();
            using (context.EnterContextualReflection())
            {
                var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
                var type = assembly.GetType(typeName, true);
                var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                    null, signature, null);
                if (method == null || (!method.IsPublic && !method.IsAssembly) || method.IsGenericMethod ||
                    type.IsGenericType || method.GetCustomAttribute<System.Runtime.CompilerServices.AsyncStateMachineAttribute>() != null ||
                    method.ReturnType != invoke.ReturnType ||
                    !method.GetParameters().Select(p => p.ParameterType).SequenceEqual(signature))
                    throw new ArgumentException("Target must be a public or internal non-generic static method with exactly the delegate's runtime signature.");
                binding = new Binding { Method = method };
                bindings.Add(binding);
            }
        }
        var parameters = signature.Select((t, i) => Expression.Parameter(t, "arg" + i)).ToArray();
        var call = Expression.Call(Expression.Constant(this), typeof(ApplicationHostContext).GetMethod(nameof(Invoke), BindingFlags.Instance | BindingFlags.NonPublic),
            Expression.Constant(binding), Expression.NewArrayInit(typeof(object), parameters.Select(p => Expression.Convert(p, typeof(object)))));
        Expression body = invoke.ReturnType == typeof(void) ? Expression.Block(call, Expression.Empty()) : Expression.Convert(call, invoke.ReturnType);
        return Expression.Lambda<TDelegate>(body, parameters).Compile();
    }

    sealed class Binding { internal MethodInfo Method; }

    object Invoke(Binding binding, object[] args)
    {
        OpenTapLoadContext current;
        MethodInfo method;
        var thread = Environment.CurrentManagedThreadId;
        lock (sync)
        {
            ThrowIfDisposed();
            active++;
            callers.TryGetValue(thread, out var count);
            callers[thread] = count + 1;
            current = context;
            method = binding.Method;
        }
        try
        {
            using (current.EnterContextualReflection())
            {
                try { return method.Invoke(null, args); }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                    throw;
                }
            }
        }
        finally
        {
            lock (sync)
            {
                active--;
                if (--callers[thread] == 0) callers.Remove(thread);
                Monitor.PulseAll(sync);
            }
        }
    }

    void ThrowIfDisposed()
    {
        if (disposed) throw new ObjectDisposedException(nameof(ApplicationHostContext));
    }

    /// <summary>Stops new calls, waits for synchronous calls, shuts down the engine and requests unloading.
    /// Delegates retained by callers reject further calls and do not retain hosted methods after disposal.
    /// Calling Dispose from inside an active hosted invocation is unsupported.</summary>
    public void Dispose()
    {
        OpenTapLoadContext unloading;
        Action notify;
        lock (sync)
        {
            if (callers.ContainsKey(Environment.CurrentManagedThreadId))
                throw new InvalidOperationException("Cannot dispose a hosting context from inside one of its active invocations.");
            if (disposed)
            {
                if (disposingThread == Environment.CurrentManagedThreadId) return;
                while (!cleanupComplete) Monitor.Wait(sync);
                return;
            }
            disposed = true;
            disposingThread = Environment.CurrentManagedThreadId;
            while (active != 0) Monitor.Wait(sync);
            unloading = context;
            context = null;
            notify = shutdown;
            shutdown = null;
            foreach (var binding in bindings) binding.Method = null;
            bindings.Clear();
        }
        try
        {
            using (unloading.EnterContextualReflection()) notify?.Invoke();
        }
        finally
        {
            unloading.ReleaseEngine();
            unloading.Unload();
            lock (sync) { cleanupComplete = true; Monitor.PulseAll(sync); }
        }
    }
}
