using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using NUnit.Framework;
using OpenTap.Hosting;

namespace OpenTap.Engine.UnitTests;

[TestFixture]
[NonParallelizable]
public class ApplicationHostIsolationTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void DefaultEngineExcludesForeignContextsRegardlessOfCollectibility(bool collectible)
    {
        PluginManager.Initialize(); // Subscribe before the foreign assembly is loaded.
        var name = "ForeignContext" + Guid.NewGuid().ToString("N");
        var compiled = CodeGen.BuildCode("public class Marker {}", name);
        Assert.IsTrue(compiled.Success, compiled.Log);
        var foreign = new AssemblyLoadContext(name, isCollectible: collectible);
        try
        {
            using var stream = new MemoryStream(compiled.Bytes);
            var assembly = foreign.LoadFromStream(stream);
            Assert.AreEqual(collectible, assembly.IsCollectible);
            Assert.IsTrue(AssemblyLoading.IsVisible(typeof(PluginManager).Assembly));
            Assert.IsTrue(AssemblyLoading.IsVisible(typeof(IsolationEntry).Assembly));
            Assert.IsFalse(AssemblyLoading.IsVisible(assembly));
            Assert.IsNull(PluginManager.ResolveAssembly(assembly.FullName),
                "The process-wide AssemblyLoad handler must not cache a foreign assembly.");

            // A separately loaded engine must scope its default predicate to its
            // own context, even before runtime hosting callbacks are configured.
            var privateEngine = foreign.LoadFromAssemblyPath(typeof(PluginManager).Assembly.Location);
            var loading = privateEngine.GetType("OpenTap.AssemblyLoading", true);
            var visible = (Func<Assembly, bool>)loading.GetField("IsVisible", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            Assert.IsTrue(visible(privateEngine));
            Assert.IsTrue(visible(assembly));
            Assert.IsFalse(visible(typeof(PluginManager).Assembly));
        }
        finally { if (collectible) foreign.Unload(); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CooperativeContextIsCollectibleEvenWithRetainedBinding(bool retainBinding)
    {
        var state = CreateDisposedContext(retainBinding);
        AssertCollected(state.Context);
        AssertCollected(state.Assembly);
        if (state.Call != null)
            Assert.Throws<ObjectDisposedException>(() => state.Call());
        // Locals can stop being GC roots before their lexical scope ends. Keep
        // the caller's delegate and disposed handle alive through the collection
        // assertions, proving that retaining them does not retain the hosted graph.
        GC.KeepAlive(state.Call);
        GC.KeepAlive(state.Host);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (WeakReference Context, WeakReference Assembly, Func<int> Call, ApplicationHostContext Host) CreateDisposedContext(bool retainBinding)
    {
        var host = new ApplicationHost.Builder().Build();
        var weak = host.CreateDelegate(() => IsolationEntry.ContextReference())();
        var assembly = host.CreateDelegate(() => IsolationEntry.AssemblyReference())();
        var call = host.CreateDelegate(() => IsolationEntry.Count());
        Assert.AreEqual(1, call());
        Assert.AreEqual(2, call());
        host.Dispose();
        return (weak, assembly, retainBinding ? call : null, retainBinding ? host : null);
    }

    [Test]
    public void ProcessExitSubscriptionCanBeRemovedDuringContextDisposal()
    {
        var state = SubscribeAndDispose();
        Assert.AreEqual(1, state.Notifications);
        AssertCollected(state.Context);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (WeakReference Context, int Notifications) SubscribeAndDispose()
    {
        int notifications = 0;
        using var host = new ApplicationHost.Builder().Build();
        var weak = host.CreateDelegate(() => IsolationEntry.ContextReference())();
        var register = host.CreateDelegate((Action notify) => IsolationEntry.RegisterProcessExitCleanup(notify));
        register(() => notifications++);
        host.Dispose();
        return (weak, notifications);
    }

    static void AssertCollected(WeakReference reference)
    {
        for (int i = 0; i < 30 && reference.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(50);
        }
        Assert.IsFalse(reference.IsAlive, "A cooperative disposed context is still rooted.");
    }

    [Test]
    public void InvocationFailureRestoresScopeAndLeavesContextUsable()
    {
        using var host = new ApplicationHost.Builder().Build();
        var fail = host.CreateDelegate(() => IsolationEntry.Fail());
        Assert.Throws<InvalidOperationException>(() => fail());
        Assert.IsNull(AssemblyLoadContext.CurrentContextualReflectionContext);
        var call = host.CreateDelegate(() => IsolationEntry.Count());
        Assert.AreEqual(1, call());
        Assert.AreEqual(2, call());
    }

    [Test]
    public void SiblingContextsResolveConflictingDependenciesIndependently()
    {
        var directory = Path.Combine(Path.GetTempPath(), "HostIsolation-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var name = "PrivateDependency" + Guid.NewGuid().ToString("N");
            var firstPath = WriteAssembly(directory, "v1", name, 1);
            var secondPath = WriteAssembly(directory, "v2", name, 2);
            var contexts = ExerciseSiblingContexts(firstPath, secondPath, name);
            // On Windows the loaded DLLs remain locked until unloading completes.
            // Dispose only requests unloading; collect after the helper's stack,
            // including its invocation locals, has gone away before deleting files.
            AssertCollected(contexts.First);
            AssertCollected(contexts.Second);
        }
        finally { Directory.Delete(directory, true); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (WeakReference First, WeakReference Second) ExerciseSiblingContexts(string firstPath, string secondPath, string name)
    {
        using var first = new ApplicationHost.Builder().WithPreloadedAssemblyPath(firstPath).Build();
        using var second = new ApplicationHost.Builder().WithPreloadedAssemblyPath(secondPath).Build();
        var firstContext = first.CreateDelegate(() => IsolationEntry.ContextReference())();
        var secondContext = second.CreateDelegate(() => IsolationEntry.ContextReference())();
        var readFirst = first.CreateDelegate((string identity) => IsolationEntry.DependencyValue(identity));
        var readSecond = second.CreateDelegate((string identity) => IsolationEntry.DependencyValue(identity));
        Assert.AreEqual(1, readFirst(name));
        Assert.AreEqual(2, readSecond(name));
        Assert.AreEqual(1, readFirst(name), "Creating/invoking a sibling must not replace the first context's binding.");
        first.Dispose();
        Assert.AreEqual(2, readSecond(name));
        return (firstContext, secondContext);
    }

    [Test]
    public void ConflictingPreloadsFailAndReleasePartiallyBuiltContext()
    {
        var directory = Path.Combine(Path.GetTempPath(), "HostPreloadConflict-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var name = "ConflictingPreload" + Guid.NewGuid().ToString("N");
            var first = WriteAssembly(directory, "v1", name, 1);
            var second = WriteAssembly(directory, "v2", name, 2);
            var weak = FailConflictingBuild(first, second);
            AssertCollected(weak);
        }
        finally { Directory.Delete(directory, true); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference FailConflictingBuild(string first, string second)
    {
        WeakReference weak = null;
        // AssemblyLoad is process-wide; capture only a WeakReference to the context
        // whose first preload is observed and always remove this test subscription.
        AssemblyLoadEventHandler loaded = (_, args) => {
            if (args.LoadedAssembly.Location == first)
                weak = new WeakReference(AssemblyLoadContext.GetLoadContext(args.LoadedAssembly));
        };
        AppDomain.CurrentDomain.AssemblyLoad += loaded;
        try
        {
            Assert.Throws<FileLoadException>(() => new ApplicationHost.Builder()
                .WithPreloadedAssemblyPath(first).WithPreloadedAssemblyPath(second).Build());
        }
        finally { AppDomain.CurrentDomain.AssemblyLoad -= loaded; }
        Assert.IsNotNull(weak);
        return weak;
    }

    [Test]
    public void CallerAndHostedCopiesHaveDistinctTypeIdentity()
    {
        using var host = new ApplicationHost.Builder().Build();
        var create = host.CreateDelegate(() => IsolationEntry.CreateValue());
        var hosted = create();
        Assert.AreEqual(typeof(IsolationValue).FullName, hosted.GetType().FullName);
        Assert.AreNotEqual(typeof(IsolationValue), hosted.GetType());
        Assert.Throws<InvalidCastException>(() => { var value = (IsolationValue)hosted; });
        var echo = host.CreateDelegate((object value) => IsolationEntry.Echo(value));
        var caller = new IsolationValue();
        Assert.AreSame(caller, echo(caller), "Passing a caller object by reference does not rebind its runtime type.");
    }

    static string WriteAssembly(string directory, string subdirectory, string name, int version)
    {
        var path = Path.Combine(directory, subdirectory, name + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var compiled = CodeGen.BuildCode($"[assembly: System.Reflection.AssemblyVersion(\"{version}.0.0.0\")] public static class Dependency {{ public static int Value() => {version}; }}", name);
        Assert.IsTrue(compiled.Success, compiled.Log);
        File.WriteAllBytes(path, compiled.Bytes);
        return path;
    }
}

public sealed class IsolationValue { }

public static class IsolationEntry
{
    static int count;
    public static int Count() => ++count;
    public static void Fail() => throw new InvalidOperationException("Expected failure");
    public static WeakReference ContextReference() => new(AssemblyLoadContext.GetLoadContext(typeof(IsolationEntry).Assembly));
    public static WeakReference AssemblyReference() => new(typeof(IsolationEntry).Assembly);
    public static object CreateValue() => new IsolationValue();
    public static object Echo(object value) => value;
    public static int DependencyValue(string identity) => (int)Assembly.Load(identity).GetType("Dependency").GetMethod("Value").Invoke(null, null);
    public static void RegisterProcessExitCleanup(Action notify)
    {
        EventHandler cleanup = null;
        bool cleaned = false;
        cleanup = (_, __) => {
            AppDomain.CurrentDomain.ProcessExit -= cleanup;
            ApplicationContext.Disposing -= cleanup;
            if (cleaned) return;
            cleaned = true;
            notify();
        };
        AppDomain.CurrentDomain.ProcessExit += cleanup;
        ApplicationContext.Disposing += cleanup;
    }
}
