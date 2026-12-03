using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace OpenTap.UnitTests
{
    [TestFixture]
    public class ResourceOpenListenerLifecycleTests
    {
        public class DummyInstrument : Instrument
        {
            public bool FailOpen { get; set; }
            public override void Open()
            {
                if (FailOpen)
                    throw new InvalidOperationException("Deliberate dummy instrument open failure");
                base.Open();
            }
        }

        [AllowAnyChild]
        public class DummyStep : TestStep
        {
            public DummyInstrument Instrument { get; set; }
            public override void Run() => RunChildSteps();
        }

        public class BookkeepingListener : ResultListener
        {
            readonly HashSet<Guid> starts = new HashSet<Guid>();
            public readonly List<TestStepRun> Completions = new List<TestStepRun>();
            public override void OnTestStepRunStart(TestStepRun run) => starts.Add(run.Id);
            public override void OnTestStepRunCompleted(TestStepRun run)
            {
                Completions.Add(run);
                if (!starts.Contains(run.Id))
                    throw new InvalidOperationException("Completion was delivered without a corresponding start callback.");
            }
        }

        [Test]
        public void ResourceOpenFailureHasBalancedStepCallbacks([Values] bool failOpen, [Values] bool nested, [Values] bool lazy)
        {
            using (Session.Create(SessionOptions.OverlayComponentSettings))
            {
                EngineSettings.Current.ResourceManagerType = lazy ? (IResourceManager)new LazyResourceManager() : new ResourceTaskManager();
                var leaf = new DummyStep { Instrument = new DummyInstrument { FailOpen = failOpen } };
                var root = nested ? new DummyStep { Instrument = new DummyInstrument(), ChildTestSteps = { leaf } } : leaf;
                var plan = new TestPlan { ChildTestSteps = { root } };
                var listener = new BookkeepingListener();

                var run = plan.Execute(new IResultListener[] { listener });

                // A listener that throws is removed as faulty, so this verifies every completion had a start.
                CollectionAssert.Contains(run.ResultListeners, listener);
                Assert.AreEqual(failOpen ? Verdict.Error : Verdict.NotSet, run.Verdict);
                // The eager resource manager opens all resources before the root step runs, so only the root
                // is reported. The lazy one opens per step, so a nested leaf runs (and fails) under the root.
                Assert.AreEqual(nested && !(failOpen && !lazy) ? 2 : 1, listener.Completions.Count);
            }
        }
    }
}
