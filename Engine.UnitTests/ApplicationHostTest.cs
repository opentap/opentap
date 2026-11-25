using System;
using System.Reflection;
using System.IO;
using System.Runtime.Loader;
using System.Threading;
using NUnit.Framework;

namespace OpenTap.Engine.UnitTests
{
    [TestFixture]
    public class ApplicationHostTest
    {
        [Test]
        public void HostingPreservesProcessEntryAssembly()
        {
            using var host = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.ProcessEntry), null);
            Assert.AreSame(Assembly.GetEntryAssembly(), host.Result);
        }

        [Test]
        public void ReloadsApplicationAndEngineAndReturnsResult()
        {
            var context = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.Run), "payload");
            var result = (object[])context.Result;
            try
            {
                Assert.AreEqual("payload", result[0]);
                Assert.AreEqual(typeof(ApplicationHostEntry).Assembly.Location, result[1]);
                Assert.AreEqual("OpenTAP", result[2]);
                Assert.AreEqual(false, result[3], "The entry must execute against a second engine copy.");
            }
            finally { context.Dispose(); }
            Assert.Throws<ObjectDisposedException>(() => { var ignored = context.Result; });
            Assert.AreEqual("payload", result[0], "A result explicitly retained by the caller remains usable.");
            context.Dispose(); // idempotent
        }

        [Test]
        public void EntryFailureIsUnwrappedAndNullInputAndOutputAreSupported()
        {
            Assert.Throws<InvalidOperationException>(() =>
                HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.Fail), null));
            using (var context = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.Echo), null))
                Assert.IsNull(context.Result);
        }

        [Test]
        public void ObjectArrayInputIsPassedAsOneArgumentWithoutConversion()
        {
            var input = new object[] { "payload", 42 };
            using (var context = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.Echo), input))
                Assert.AreSame(input, context.Result);
        }

        [Test]
        public void ValueTupleArraysCanBeCastAndUsedByCaller()
        {
            (string operation, string package)[] commands;
            using (var context = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.Commands), null))
            {
                var result = (object[])context.Result;
                Assert.AreEqual("restart-session", result[0]);
                commands = ((string operation, string package)[])result[1];
                Assert.AreEqual(("remove", "CSV:9.13.0"), commands[0]);
                Assert.AreEqual(("add", "CSV:9.14.0"), commands[1]);
                Assert.AreEqual(typeof((string, string)[]), commands.GetType());
                Assert.AreEqual(AssemblyLoadContext.Default,
                    AssemblyLoadContext.GetLoadContext(commands[0].GetType().Assembly));
            }
            Assert.AreEqual("CSV:9.14.0", commands[1].package);
        }

        [Test]
        public void ReferenceTupleArraysCanBeCastAndUsedByCaller()
        {
            using (var context = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.ReferenceTuples), null))
            {
                var result = (Tuple<string, string>[])context.Result;
                Assert.AreEqual("remove", result[0].Item1);
                Assert.AreEqual("CSV:9.13.0", result[0].Item2);
            }
        }

        [Test]
        public void NestedHostsRestoreOuterContextAndRequestUnloading()
        {
            int unloading = 0;
            Action onUnload = () => Interlocked.Increment(ref unloading);
            using (var context = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.Nested), onUnload))
            {
                Assert.AreEqual("outer-resumed", context.Result);
                Assert.AreEqual(1, unloading, "Inner disposal must request unload while outer remains alive.");
            }
            Assert.AreEqual(2, unloading, "Outer disposal must also request unload.");
        }

        [Test]
        public void DisposalNotifiesOnlyItsInstanceAndCancelsCooperativeChildren()
        {
            int notified = 0, cancelled = 0;
            var input = new object[] { (Action)(() => Interlocked.Increment(ref notified)),
                (Action)(() => Interlocked.Increment(ref cancelled)), false };
            var first = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.Lifecycle), input);
            var second = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.Lifecycle), input);
            try
            {
                first.Dispose();
                first.Dispose();
                Assert.AreEqual(1, notified);
                Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref cancelled) == 1, 5000));
                Assert.AreEqual(1, cancelled);
                Assert.AreEqual("running", second.Result);
            }
            finally { first.Dispose(); second.Dispose(); }
            Assert.AreEqual(2, notified);
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref cancelled) == 2, 5000));
        }

        [Test]
        public void FailedEntryStillNotifiesAndCancelsChildren()
        {
            int notified = 0, cancelled = 0;
            Assert.Throws<InvalidOperationException>(() => HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.Lifecycle), new object[] {
                    (Action)(() => Interlocked.Increment(ref notified)),
                    (Action)(() => Interlocked.Increment(ref cancelled)), true }));
            Assert.AreEqual(1, notified);
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref cancelled) == 1, 5000));
        }

        [Test]
        public void DisposalDoesNotWaitForNonCooperativeWorkAndStopsLogProcessor()
        {
            using (var release = new ManualResetEventSlim())
            {
                var host = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.NonCooperative), release);
                var threads = (Thread[])host.Result;
                try
                {
                    var disposing = System.Threading.Tasks.Task.Run(() => host.Dispose());
                    Assert.IsTrue(disposing.Wait(5000), "Disposal waited for non-cooperative plugin work.");
                    Assert.IsTrue(threads[0].IsAlive, "Non-cooperative work must not be forcibly terminated.");
                    Assert.IsTrue(threads[1].Join(5000), "Engine log processor did not exit.");
                }
                finally { release.Set(); host.Dispose(); }
                Assert.IsTrue(threads[0].Join(5000));
            }
        }

        [Test]
        public void DisposalClosesEngineOwnedSessionLogFile()
        {
            var path = Path.Combine(Path.GetTempPath(), "HostLog-" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                using (var host = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.SessionLog), path))
                    Assert.AreEqual(path, host.Result);
                using (var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    Assert.Greater(file.Length, 0);
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Test]
        public void InitializedContextSupportsReusableDelegatesAndBothBindingForms()
        {
            using var host = new OpenTap.Hosting.ApplicationHost.Builder().Build();
            var echo = host.CreateDelegate((object value) => ApplicationHostEntry.Echo(value));
            Assert.AreEqual("first", echo("first"));
            Assert.AreEqual("second", echo("second"));
            var fileEcho = host.CreateDelegate<Func<object, object>>(
                typeof(ApplicationHostEntry).Assembly.Location, typeof(ApplicationHostEntry).FullName,
                nameof(ApplicationHostEntry.Echo));
            Assert.AreEqual("file", fileEcho("file"));
            host.Dispose();
            Assert.Throws<ObjectDisposedException>(() => echo(null));
            Assert.Throws<ObjectDisposedException>(() => host.CreateDelegate((object value) => ApplicationHostEntry.ProcessEntry(value)));
        }

        [Test]
        public void ExpressionBindingDoesNotExecuteAndRunsInPrivateContext()
        {
            using var host = new OpenTap.Hosting.ApplicationHost.Builder().Build();
            ApplicationHostEntry.CallCount = 0;
            Action run = host.CreateDelegate(() => ApplicationHostEntry.CountCall());
            Assert.AreEqual(0, ApplicationHostEntry.CallCount);
            run(); run();
            var count = host.CreateDelegate(() => ApplicationHostEntry.ReadCount());
            Assert.AreEqual(2, count());
            Assert.AreEqual(0, ApplicationHostEntry.CallCount);
            var add = host.CreateDelegate((int a, int b) => ApplicationHostEntry.Add(a, b));
            Assert.AreEqual(7, add(3, 4));
            var addToCount = host.CreateDelegate((int a, int b) => ApplicationHostEntry.AddToCount(a, b));
            addToCount(3, 4);
            Assert.AreEqual(9, count());
            var reflection = host.CreateDelegate(() => ApplicationHostEntry.ReflectionContext());
            Assert.AreEqual("OpenTAP", reflection());
            Assert.IsNull(AssemblyLoadContext.CurrentContextualReflectionContext);
            var captured = "bad";
            Assert.Throws<ArgumentException>(() => host.CreateDelegate(() => ApplicationHostEntry.Echo(captured)));
            Assert.Throws<ArgumentException>(() => host.CreateDelegate((object x) => ApplicationHostEntry.Echo(x.ToString())));
        }

        [Test]
        public void SettingsSnapshotIsDeserializedInCallerAfterHostedScopeEnds()
        {
            using var host = new OpenTap.Hosting.ApplicationHost.Builder().Build();
            var getXml = host.CreateDelegate(() => ApplicationHostEntry.SettingsXml());
            Func<EngineSettings> getSettings = () => (EngineSettings)new TapSerializer()
                .DeserializeFromString(getXml(), TypeData.FromType(typeof(EngineSettings)));
            var snapshot = getSettings();
            Assert.AreEqual(typeof(EngineSettings), snapshot.GetType());
            Assert.AreNotSame(EngineSettings.Current, snapshot);
            Assert.IsNull(AssemblyLoadContext.CurrentContextualReflectionContext);
        }

        [Test]
        public void DisposalWaitsForActiveInvocationAndRejectsEscapedDelegates()
        {
            var host = new OpenTap.Hosting.ApplicationHost.Builder().Build();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var call = host.CreateDelegate((Action callback) => ApplicationHostEntry.CallCallback(callback));
            var running = System.Threading.Tasks.Task.Run(() => call(() => { entered.Set(); release.Wait(); }));
            Assert.IsTrue(entered.Wait(5000));
            var disposal = System.Threading.Tasks.Task.Run(() => host.Dispose());
            try { Assert.IsFalse(disposal.Wait(100), "Disposal must wait for active calls."); }
            finally { release.Set(); }
            Assert.IsTrue(System.Threading.Tasks.Task.WaitAll(new[] { running, disposal }, 5000));
            Assert.Throws<ObjectDisposedException>(() => call(() => { }));
            host.Dispose();
        }

        [Test]
        public void DisposalFromActiveInvocationIsRejectedWithoutDeadlock()
        {
            using var host = new OpenTap.Hosting.ApplicationHost.Builder().Build();
            var call = host.CreateDelegate((Action callback) => ApplicationHostEntry.CallCallback(callback));
            Assert.Throws<InvalidOperationException>(() => call(() => host.Dispose()));
            call(() => { });
        }

        [Test]
        public void PathPreloadPinsVersionBeforeDelegateBindingAndIsReusable()
        {
            var name = "Preload" + Guid.NewGuid().ToString("N");
            var directory = Path.Combine(Path.GetTempPath(), name);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, name + ".dll");
            var code = CodeGen.BuildCode("[assembly: System.Reflection.AssemblyVersion(\"2.0.0.0\")] public class Marker {}", name);
            Assert.IsTrue(code.Success, code.Log);
            File.WriteAllBytes(path, code.Bytes);
            try
            {
                var builder = new OpenTap.Hosting.ApplicationHost.Builder().WithPreloadedAssemblyPath(path);
                using var first = builder.Build();
                using var second = builder.Build();
                var load1 = first.CreateDelegate((string identity) => ApplicationHostEntry.LoadIdentity(identity));
                var load2 = second.CreateDelegate((string identity) => ApplicationHostEntry.LoadIdentity(identity));
                var assembly1 = (Assembly)load1(name);
                var assembly2 = (Assembly)load2(name);
                Assert.AreEqual(new Version(2, 0, 0, 0), assembly1.GetName().Version);
                Assert.AreEqual(path, assembly1.Location);
                Assert.AreNotSame(assembly1, assembly2);
                Assert.AreNotSame(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(assembly1));
            }
            finally { try { Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        [Test]
        public void IdentityPreloadsSelectExactVersionAndSnapshotAssemblyName()
        {
            var name = "IdentityPreload" + Guid.NewGuid().ToString("N");
            var directory = Path.Combine(Path.GetDirectoryName(typeof(TestPlan).Assembly.Location), "Dependencies", name);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, name + ".dll");
            var code = CodeGen.BuildCode("[assembly: System.Reflection.AssemblyVersion(\"2.0.0.0\")] public class Marker {}", name);
            Assert.IsTrue(code.Success, code.Log);
            File.WriteAllBytes(path, code.Bytes);
            try
            {
                var identity = new AssemblyName(name + ", Version=2.0.0.0");
                var builder = new OpenTap.Hosting.ApplicationHost.Builder().WithPreloadedAssembly(identity);
                identity.Version = new Version(3, 0, 0, 0);
                using var host = builder.Build();
                var load = host.CreateDelegate((string value) => ApplicationHostEntry.LoadIdentity(value));
                Assert.AreEqual(new Version(2, 0, 0, 0), ((Assembly)load(name)).GetName().Version);
                Assert.Throws<FileNotFoundException>(() => new OpenTap.Hosting.ApplicationHost.Builder()
                    .WithPreloadedAssembly(name + ", Version=1.0.0.0").Build());
            }
            finally { try { Directory.Delete(directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        [Test]
        public void PartialSignedIdentityAllowsOmittedTokenButHonorsExplicitToken()
        {
            var identity = typeof(System.Text.Json.JsonSerializer).Assembly.GetName();
            using var host = new OpenTap.Hosting.ApplicationHost.Builder()
                .WithPreloadedAssembly(identity.Name + ", Version=" + identity.Version).Build();
            Assert.Throws<FileNotFoundException>(() => new OpenTap.Hosting.ApplicationHost.Builder()
                .WithPreloadedAssembly(identity.Name + ", Version=" + identity.Version + ", PublicKeyToken=0000000000000000").Build());
            Assert.Throws<FileNotFoundException>(() => new OpenTap.Hosting.ApplicationHost.Builder()
                .WithPreloadedAssembly(identity.Name + ", Version=" + identity.Version + ", PublicKeyToken=null").Build());
        }

        [Test]
        public void MissingPreloadFailsBuild()
        {
            Assert.Throws<FileNotFoundException>(() => new OpenTap.Hosting.ApplicationHost.Builder()
                .WithPreloadedAssemblyPath(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dll")).Build());
        }

        [Test]
        public void FileEntryPointDoesNotLoadEntryAssemblyIntoParent()
        {
            var name = "FileEntry" + Guid.NewGuid().ToString("N");
            var path = Path.Combine(Path.GetTempPath(), name + ".dll");
            var compiled = CodeGen.BuildCode(@"public static class Entry {
                public static object Run(object argument) {
                    return argument;
                }
            }", name);
            Assert.IsTrue(compiled.Success, compiled.Log);
            File.WriteAllBytes(path, compiled.Bytes);
            try
            {
                using var host = new OpenTap.Hosting.ApplicationHost.Builder().Build();
                var run = host.CreateDelegate<Func<object, object>>(path, "Entry", "Run");
                Assert.AreEqual("private-only", run("private-only"));
                Assert.IsFalse(System.Linq.Enumerable.Any(AssemblyLoadContext.Default.Assemblies, a => a.GetName().Name == name));
            }
            finally { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        [Test]
        public void SupportsInternalEntryPointsButRejectsPrivateAndProtectedMethods()
        {
            using var host = new OpenTap.Hosting.ApplicationHost.Builder().Build();
            var run = host.CreateDelegate((object value) => NonPublicHostEntry.InternalEntry(value));
            Assert.AreEqual("internal", run("internal"));
            foreach (var method in new[] { "PrivateEntry", "ProtectedEntry" })
                Assert.Throws<ArgumentException>(() => host.CreateDelegate<Func<object, object>>(
                    typeof(NonPublicHostEntry).Assembly.Location, typeof(NonPublicHostEntry).FullName, method));
        }

        [Test]
        public void RejectsInvalidEntrySignatures()
        {
            Assert.Throws<ArgumentException>(() =>
                HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.InvalidReturn), null));
            Assert.Throws<ArgumentException>(() =>
                HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ApplicationHostEntry.InvalidParameter), null));
        }
    }

    // Keeps lifecycle tests concise while exercising the delegate-based API.
    internal sealed class HostInvocation : IDisposable
    {
        readonly ApplicationHostContext host;
        object result;
        bool disposed;
        HostInvocation(ApplicationHostContext host, object result) { this.host = host; this.result = result; }
        internal object Result => !disposed ? result : throw new ObjectDisposedException(nameof(HostInvocation));
        internal static HostInvocation Start(Type type, string method, object argument)
        {
            var host = new OpenTap.Hosting.ApplicationHost.Builder().Build();
            try
            {
                var call = host.CreateDelegate<Func<object, object>>(type.Assembly.Location, type.FullName, method);
                return new HostInvocation(host, call(argument));
            }
            catch { host.Dispose(); throw; }
        }
        public void Dispose() { disposed = true; result = null; host.Dispose(); }
    }

    internal class NonPublicHostEntry
    {
        internal static object InternalEntry(object argument) => argument;
        private static object PrivateEntry(object argument) => argument;
        protected static object ProtectedEntry(object argument) => argument;
    }

    public class HostedMeasurementStep : TestStep
    {
        public override void Run()
        {
            Log.Info("Executing hosted measurement.");
            Results.Publish("Measurement", new System.Collections.Generic.List<string> { "Voltage" }, 1.23);
            UpgradeVerdict(Verdict.Pass);
        }
    }

    public class HostedPlanListener : ResultListener
    {
        public int Results;
        public int CompletedSteps;
        public bool Completed;
        public override void OnResultPublished(Guid stepRunId, ResultTable result) => Results++;
        public override void OnTestStepRunCompleted(TestStepRun stepRun) => CompletedSteps++;
        public override void OnTestPlanRunCompleted(TestPlanRun planRun, Stream logStream) => Completed = true;
    }

    public static class ApplicationHostEntry
    {
        public static object LoadIdentity(string identity) => Assembly.Load(identity);
        public static string SettingsXml() => new TapSerializer().SerializeToString(EngineSettings.Current);
        public static int CallCount;
        public static void CountCall() => CallCount++;
        public static int ReadCount() => CallCount;
        public static int Add(int a, int b) => a + b;
        public static void AddToCount(int a, int b) => CallCount += a + b;
        public static string ReflectionContext() => AssemblyLoadContext.CurrentContextualReflectionContext?.Name;
        public static void CallCallback(Action callback) => callback();
        public static object ProcessEntry(object argument) => Assembly.GetEntryAssembly();
        public static object Run(object argument)
        {
            return new object[]
            {
                argument,
                typeof(ApplicationHostEntry).Assembly.Location,
                AssemblyLoadContext.GetLoadContext(typeof(ApplicationContext).Assembly).Name,
                AssemblyLoadContext.GetLoadContext(typeof(ApplicationContext).Assembly) == AssemblyLoadContext.Default
            };
        }
        public static object Nested(object argument)
        {
            var outer = AssemblyLoadContext.GetLoadContext(typeof(ApplicationContext).Assembly);
            if (!outer.IsCollectible || AssemblyLoadContext.CurrentContextualReflectionContext != outer)
                throw new Exception("Outer host is not collectible or has the wrong reflection context.");
            var onUnload = (Action)argument;
            outer.Unloading += _ => onUnload();
            using (var inner = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(Inner), new object[] { new WeakReference(outer), onUnload }))
            {
                if ((string)inner.Result != "inner-completed") throw new Exception("Wrong nested result.");
            }
            if (AssemblyLoadContext.CurrentContextualReflectionContext != outer ||
                AssemblyLoadContext.GetLoadContext(typeof(ApplicationContext).Assembly) != outer)
                throw new Exception("Nested invocation did not restore the outer context.");
            // Verify ordinary outer execution continues after requesting inner unload.
            if ((string)Echo("outer-resumed") != "outer-resumed")
                throw new Exception("Outer execution did not resume.");
            return "outer-resumed";
        }

        public static object Inner(object argument)
        {
            var args = (object[])argument;
            var inner = AssemblyLoadContext.GetLoadContext(typeof(ApplicationContext).Assembly);
            inner.Unloading += _ => ((Action)args[1])();
            if (!inner.IsCollectible || ReferenceEquals(inner, ((WeakReference)args[0]).Target) ||
                AssemblyLoadContext.CurrentContextualReflectionContext != inner)
                throw new Exception("Inner host did not create an independent collectible context.");
            return "inner-completed";
        }

        public static object ExecutePlan(object argument)
        {
            PluginManager.GetPlugins<TestStep>();
            var plan = new TestPlan();
            plan.Steps.Add(new OpenTap.Plugins.BasicSteps.DelayStep { DelaySecs = 0.01 });
            plan.Steps.Add(new HostedMeasurementStep());
            var listener = new HostedPlanListener();
            var run = plan.Execute(new IResultListener[] { listener });
            if (run.Verdict != Verdict.Pass || listener.Results != 1 || listener.CompletedSteps != 2 || !listener.Completed)
                throw new Exception("Hosted test plan or result delivery failed.");
            if ((string)argument == "inner") return "inner-plan-passed";
            using (var inner = HostInvocation.Start(typeof(ApplicationHostEntry), nameof(ExecutePlan), "inner"))
                return new[] { "outer-plan-passed", (string)inner.Result };
        }

        public static object SessionLog(object argument)
        {
            SessionLogs.SkipStartupInfo = true;
            SessionLogs.Initialize((string)argument);
            return SessionLogs.GetSessionLogFilePath();
        }

        public static object NonCooperative(object argument)
        {
            var release = (ManualResetEventSlim)argument;
            Thread worker = null;
            using (var started = new ManualResetEventSlim())
            {
                TapThread.Start(() =>
                {
                    worker = Thread.CurrentThread;
                    started.Set();
                    release.Wait();
                    Log.CreateSource("Late work").Info("Logging after shutdown must not wait for a stopped processor.");
                });
                if (!started.Wait(5000)) throw new Exception("Worker failed to start.");
            }
            var logContext = typeof(Log).GetField("rootLogContext", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            var processor = (Thread)logContext.GetType().GetField("processor", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(logContext);
            return new[] { worker, processor };
        }

        public static object Lifecycle(object argument)
        {
            var input = (object[])argument;
            var context = AssemblyLoadContext.GetLoadContext(typeof(ApplicationContext).Assembly);
            var root = TapThread.Current;
            ApplicationContext.Disposing += (_, __) => throw new InvalidOperationException("Failing notification");
            ApplicationContext.Disposing += (_, __) =>
            {
                if (AssemblyLoadContext.CurrentContextualReflectionContext != context || root.AbortToken.IsCancellationRequested)
                    throw new Exception("Wrong disposal context or notification order.");
                Log.CreateSource("Lifecycle").Info("Disposal notification can still log.");
                ((Action)input[0])();
            };
            var started = new ManualResetEventSlim();
            TapThread.Start(() =>
            {
                started.Set();
                try { TapThread.Sleep(TimeSpan.FromHours(1)); }
                catch (OperationCanceledException) { ((Action)input[1])(); }
            });
            if (!started.Wait(5000)) throw new Exception("Child failed to start.");
            started.Dispose();
            if ((bool)input[2]) throw new InvalidOperationException("Entry failure");
            return "running";
        }

        public static object Fail(object argument) => throw new InvalidOperationException("Entry failure");
        public static object Echo(object argument) => argument;
        public static object Commands(object argument) => new object[]
        {
            "restart-session",
            new[] { ("remove", "CSV:9.13.0"), ("add", "CSV:9.14.0") }
        };
        public static object ReferenceTuples(object argument) => new[] { Tuple.Create("remove", "CSV:9.13.0") };
        public static void InvalidReturn(object argument) { }
        public static object InvalidParameter(object[] argument) => null;
    }
}
