using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.CompilerServices;
using System.Threading;
using Mono.Cecil;
using NUnit.Framework;
using OpenTap.Hosting;

namespace OpenTap.Engine.UnitTests;

[TestFixture]
[NonParallelizable]
public class ApplicationHostFacadeTests
{
    [Test]
    public void FrameworkTypeForwardingWorksWithBundledNetstandardSystemWebFacade()
    {
        var directory = Path.Combine(Path.GetDirectoryName(typeof(TestPlan).Assembly.Location), "Dependencies", "FacadeTest-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            // NETStandard.Library's System.Web facade forwards HttpUtility back to
            // netstandard, rather than directly to System.Web.HttpUtility.
            using (var facade = AssemblyDefinition.ReadAssembly(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location), "System.Web.dll")))
            {
                var netstandard = new AssemblyNameReference("netstandard", new Version(2, 0, 0, 0)) {
                    PublicKeyToken = new byte[] { 0xcc, 0x7b, 0x13, 0xff, 0xcd, 0x2d, 0xdd, 0x51 }
                };
                facade.MainModule.AssemblyReferences.Add(netstandard);
                foreach (var type in facade.MainModule.ExportedTypes)
                    if (type.FullName == "System.Web.HttpUtility") type.Scope = netstandard;
                facade.Write(Path.Combine(directory, "System.Web.dll"));
            }
            // OpenTAP's bundled netstandard 2.0 facade forwards the same type
            // back to System.Web. Selecting both local facades creates a cycle.
            using (var facade = AssemblyDefinition.ReadAssembly(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location), "netstandard.dll")))
            {
                facade.Name.Version = new Version(2, 0, 0, 0);
                var web = new AssemblyNameReference("System.Web", new Version(0, 0, 0, 0)) {
                    PublicKeyToken = new byte[] { 0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a }
                };
                facade.MainModule.AssemblyReferences.Add(web);
                foreach (var type in facade.MainModule.ExportedTypes)
                    if (type.FullName == "System.Web.HttpUtility") type.Scope = web;
                facade.Write(Path.Combine(directory, "netstandard.dll"));
            }
            var weak = ExerciseForwarding();
            // Windows keeps facade files locked until the context is collected.
            for (int i = 0; i < 30 && weak.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Thread.Sleep(50);
            }
            Assert.IsFalse(weak.IsAlive);
        }
        finally { Directory.Delete(directory, true); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference ExerciseForwarding()
    {
        using var host = new ApplicationHost.Builder().Build();
        var weak = host.CreateDelegate(() => FacadeEntry.ContextReference())();
        var encode = host.CreateDelegate((string text) => FacadeEntry.Encode(text));
        Assert.AreEqual("a+b", encode("a b"));
        return weak;
    }
}

public static class FacadeEntry
{
    public static WeakReference ContextReference() => new(AssemblyLoadContext.CurrentContextualReflectionContext);
    public static string Encode(string text)
    {
        var context = AssemblyLoadContext.CurrentContextualReflectionContext;
        var facade = context.LoadFromAssemblyName(new AssemblyName("System.Web, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"));
        if (AssemblyLoadContext.GetLoadContext(facade) != context) throw new Exception("System.Web did not load privately: " + facade.Location);
        var netstandard = context.LoadFromAssemblyName(new AssemblyName("netstandard, Version=2.0.0.0, Culture=neutral, PublicKeyToken=cc7b13ffcd2ddd51"));
        if (AssemblyLoadContext.GetLoadContext(netstandard) != AssemblyLoadContext.Default)
            throw new Exception("netstandard did not use the runtime facade.");
        var type = facade.GetType("System.Web.HttpUtility", throwOnError: true);
        return (string)type.GetMethod("UrlEncode", new[] { typeof(string) }).Invoke(null, new object[] { text });
    }
}
