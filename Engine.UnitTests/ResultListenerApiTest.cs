using System;
using System.Linq;
using NUnit.Framework;
using OpenTap.Plugins.BasicSteps;
using OpenTap.EngineUnitTestUtils;

namespace OpenTap.UnitTests
{
    public class ResultListenerApiTest
    {
        [Test]
        public void TestReadLog()
        {
            var logListener = new TestTraceListener();
            Log.AddListener(logListener);
            try
            {
                var rl = new RecordAllResultListener();
                var plan = new TestPlan();
                var log = new LogStep();
                
                // force the hybrid log stream to save in a file by
                // writing ~10MB log data.
                log.LogMessage = new string('A', 100000);
                var repeat = new RepeatStep() {Count = 100};
                repeat.ChildTestSteps.Add(log);
                plan.ChildTestSteps.Add(repeat);
                var run = plan.Execute(new IResultListener[] {rl});
                Log.Flush();
                Assert.AreEqual(Verdict.NotSet, run.Verdict);
                Assert.IsTrue(logListener.ErrorMessage.Count == 0);
                Assert.IsNull(run.Parameters["TestPlanPath"]);
                Assert.IsNull(run.Parameters.Find("TestPlanPath"));

            }
            finally
            {
                Log.RemoveListener(logListener);
            }
        }

        class FaultyResultListener : ResultListener
        {
            public override void OnTestStepRunStart(TestStepRun stepRun) =>
                throw new InvalidOperationException("Faulty result listener");
        }

        [Test]
        public void FaultyResultListenerIsRemovedAfterRun()
        {
            var logListener = new TestTraceListener();
            Log.AddListener(logListener);
            try
            {
                var faulty = new FaultyResultListener();
                var good = new RecordAllResultListener();
                var plan = new TestPlan();
                for (int i = 0; i < 3; i++)
                    plan.ChildTestSteps.Add(new LogStep());

                var run = plan.Execute(new IResultListener[] { faulty, good });
                Log.Flush();

                Assert.AreEqual(3, good.RunStart.Count);
                Assert.AreEqual(1, logListener.WarningMessage.Count(m => m.Contains("Removing faulty ResultListener")));
                CollectionAssert.DoesNotContain(run.ResultListeners, faulty);
                CollectionAssert.Contains(run.ResultListeners, good);
            }
            finally
            {
                Log.RemoveListener(logListener);
            }
        }
    }
}