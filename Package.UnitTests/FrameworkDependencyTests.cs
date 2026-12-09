using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using NUnit.Framework;

namespace OpenTap.Package.UnitTests
{
    [TestFixture]
    [NonParallelizable] // Changes the current directory.
    public class FrameworkDependencyTests
    {
        string previousDirectory;
        string directory;

        [SetUp]
        public void SetUp()
        {
            previousDirectory = Directory.GetCurrentDirectory();
            directory = Path.Combine(Path.GetTempPath(), "FrameworkDependency-" + Guid.NewGuid());
            Directory.CreateDirectory(directory);
            Directory.SetCurrentDirectory(directory);
            WriteAssembly("Plugin.dll", "Plugin", new Version(1, 0, 0, 0));
            WriteAssembly("Library.dll", "Library", new Version(1, 0, 0, 0));
            WriteAssembly("Facades/netstandard.dll", "netstandard", new Version(2, 0, 0, 0));
        }

        [TearDown]
        public void TearDown()
        {
            Directory.SetCurrentDirectory(previousDirectory);
            Directory.Delete(directory, true);
        }

        [Test]
        public void NetstandardIsNotBundled()
        {
            var (package, assemblies) = CreatePackage();

            package.findDependencies(new List<string>(), assemblies);

            // Library is bundled, which shows that netstandard would have been, too.
            Assert.IsTrue(package.Files.Any(f => f.RelativeDestinationPath == "Dependencies/Library.1.0.0.0/Library.dll"));
            Assert.IsFalse(package.Files.Any(f => f.RelativeDestinationPath.StartsWith("Dependencies/netstandard")));
        }

        [Test]
        public void NetstandardDoesNotAddPackageDependency()
        {
            var installed = new PackageDef { Name = "Provider", Version = SemanticVersion.Parse("1.0.0") };
            installed.AddFile("Facades/netstandard.dll");
            Directory.CreateDirectory("Packages/Provider");
            using (var stream = File.Create("Packages/Provider/package.xml"))
                installed.SaveTo(stream);
            var (package, assemblies) = CreatePackage();

            package.findDependencies(new List<string>(), assemblies);

            Assert.IsFalse(package.Dependencies.Any(d => d.Name == "Provider"));
        }

        (PackageDef, List<AssemblyData>) CreatePackage()
        {
            var searcher = new PluginSearcher();
            searcher.Search(directory);
            var assemblies = searcher.Assemblies.ToList();

            var package = new PackageDef { Name = "Test", Version = SemanticVersion.Parse("1.0.0") };
            package.AddFile("Plugin.dll");
            package.Files[0].DependentAssemblies.Add(assemblies.Single(a => a.Name == "Library"));
            package.Files[0].DependentAssemblies.Add(assemblies.Single(a => a.Name == "netstandard"));
            return (package, assemblies);
        }

        static void WriteAssembly(string path, string name, Version version)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, version), name, ModuleKind.Dll);
            assembly.Write(path);
        }
    }
}
