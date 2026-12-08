//            Copyright Keysight Technologies 2012-2019
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, you can obtain one at http://mozilla.org/MPL/2.0/.
using System;
using NUnit.Framework;
using System.Collections.Generic;
using System.Threading;
using OpenTap.Cli;
using OpenTap.Plugins.BasicSteps;

namespace OpenTap.Engine.UnitTests
{
    [TestFixture]
    public class TestPlanRunnerTests
    {
        [SetUp]
        public void AssemblyInit()
        {
            SessionLogs.Initialize(String.Format("UnitTestLog{0}.txt", DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss")));
        }

        public class CliTestStep : TestStep
        {
            TraceSource _log =  OpenTap.Log.CreateSource("CliStep");
            public override void Run()
            {
                _log.Info("Test123");
            }
        }

        [Test]
        public void RunPlanTest()
        {
            TestPlanRunner.SetSettingsDir("Default");
            TestPlan plan = new TestPlan();
            plan.Steps.Add(new CliTestStep());
            CancellationTokenSource cts = new CancellationTokenSource();
            var verdict = TestPlanRunner.RunPlanForDut(plan, new List<ResultParameter>(), cts.Token);
            Assert.AreEqual(Verdict.NotSet, verdict);
        }

        [Test]
        public void SimpleVerdictStepTest()
        {
            var setVerdict = new OpenTap.Engine.UnitTests.TestTestSteps.VerdictStep();
            TestPlan plan = new TestPlan();
            plan.Steps.Add(setVerdict);
            plan.Save("verdictPlan.TapPlan");
            var proc = TapProcessContainer.StartFromArgs("run verdictPlan.TapPlan");
            proc.WaitForEnd();
            Assert.AreEqual(0, proc.TapProcess.ExitCode);
        }
        
        
        [Test]
        public void WarningIsWrittenToStderr([Values(true, false)] bool verbose, [Values(true, false)] bool setEnv)
        {
            var plan = new TestPlan();
            plan.Steps.Add(new LogStep
            {
                LogMessage = "__WARNING__",
                Severity = LogSeverity.Warning
            });
            plan.Steps.Add(new LogStep
            {
                LogMessage = "__ERROR__",
                Severity = LogSeverity.Error
            });
            plan.Steps.Add(new LogStep
            {
                LogMessage = "__INFORMATION__",
                Severity = LogSeverity.Info
            });
            plan.Steps.Add(new LogStep
            {
                LogMessage = "__DEBUG__",
                Severity = LogSeverity.Debug
            });
            var planFile = "warningPlan.TapPlan";
            plan.Save(planFile);

            Dictionary<string, string> environment = [];
            if (setEnv)
            {
                environment["OPENTAP_WARNINGS_TO_STDERR"] = "true";
            }
            var proc = TapProcessContainer.StartFromArgs($"run {planFile}" + (verbose ? "" : " -v"), TimeSpan.FromSeconds(20), environment);
            proc.WaitForEnd();

            Assert.AreEqual(0, proc.TapProcess.ExitCode);
            if (setEnv)
            {
                StringAssert.Contains("__WARNING__", proc.StandardError);
                StringAssert.DoesNotContain("__WARNING__", proc.StandardOutput);
            }
            else
            {
                StringAssert.Contains("__WARNING__", proc.StandardOutput);
                StringAssert.DoesNotContain("__WARNING__", proc.StandardError);
            }
            StringAssert.Contains("__ERROR__", proc.StandardError);
            StringAssert.DoesNotContain("__ERROR__", proc.StandardOutput);
            
            StringAssert.DoesNotContain("__INFORMATION__", proc.StandardError);
            StringAssert.Contains("__INFORMATION__", proc.StandardOutput);
            
            StringAssert.DoesNotContain("__DEBUG__", proc.StandardError);
            if(verbose)
                StringAssert.DoesNotContain("__DEBUG__", proc.StandardOutput);
            else
                StringAssert.Contains("__DEBUG__", proc.StandardOutput);
        }

        [Test]
        public void TestUnbrowsableCliActionsHidden()
        {
            var proc = TapProcessContainer.StartFromArgs("package check-updates -h");
            proc.WaitForEnd();
            // The --startup option is unbrowsable and should not show up in the help text
            StringAssert.DoesNotContain("--startup", proc.ConsoleOutput);
        }

        [Test]
        public void TestProcessContainer()
        {
            var proc = TapProcessContainer.StartFromArgs("package list", TimeSpan.FromSeconds(100));
            proc.WaitForEnd();
            
            Assert.AreEqual(0, proc.TapProcess.ExitCode);
        }

        private string CreateCsvTestFile(string[] names, object[] values)
        {
            var newfile = "cliTestPass.csv";
            var delimiter = ",";
            if (!System.IO.File.Exists(newfile))
            {
                System.IO.File.Create(newfile).Close();
            }
            using (System.IO.TextWriter writer = System.IO.File.CreateText(newfile))
            {
                writer.WriteLine(string.Join(delimiter, "External Name", "Value"));
                for(var index = 0; index < names.Length; index++)
                {
                    writer.WriteLine(string.Join(delimiter, names[index], values[index]));
                }
            }

            return newfile;
        }

        [Test]
        public void TestPlanRunWithNullArgument()
        {
            // As ExpectedException has been removed from nunit 3, I will have a try-catch block to catch the ArgumentNullException
            bool argumentNullExceptionCaught = false;
            try
            {
                TestPlanRun testPlanRun = new TestPlanRun(null, null, DateTime.Now, 0);
            }
            catch(ArgumentNullException ex)
            {
                Assert.IsTrue(ex.Message.Contains("Value cannot be null") && ex.Message.Contains("Parameter") && ex.Message.Contains("plan"));
                argumentNullExceptionCaught = true;
            }
            
            Assert.IsTrue(argumentNullExceptionCaught, "ArgumentNullException was not thrown");
        }
    }
}
