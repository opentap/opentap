using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using System.Xml.Schema;
using Mono.Cecil;
using NUnit.Framework;
using OpenTap.Cli;

namespace OpenTap.Package.UnitTests
{
    [TestFixture]
    public class IgnoreDependencyConflictTests
    {
        [TestCase("")]
        [TestCase("http://opentap.io/schemas/package")]
        public void XmlRoundTrip(string xmlNamespace)
        {
            var xml = $"<Package Name='Test' Version='1.0.0' xmlns='{xmlNamespace}'>" +
                      "<IgnoreDependencyConflict Name='System.Text.Json'/>" +
                      "<IgnoreDependencyConflict Name='Other.Assembly'/></Package>";
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            var package = PackageDef.FromXml(input);
            CollectionAssert.AreEqual(new[] { "System.Text.Json", "Other.Assembly" }, package.IgnoredDependencyConflicts);
            Assert.IsFalse(package.MetaData.ContainsKey("IgnoreDependencyConflict"));

            using var output = new MemoryStream();
            package.SaveTo(output);
            output.Position = 0;
            var document = XDocument.Load(output);
            XNamespace ns = "http://opentap.io/schemas/package";
            CollectionAssert.AreEqual(package.IgnoredDependencyConflicts,
                document.Root.Elements(ns + "IgnoreDependencyConflict").Select(e => e.Attribute("Name").Value));
            document.Validate(PackageDef.GetXmlSchema(), (s, e) => Assert.Fail(e.Message));
            output.Position = 0;
            var reloaded = PackageDef.FromXml(output);
            CollectionAssert.AreEqual(package.IgnoredDependencyConflicts, reloaded.IgnoredDependencyConflicts);
        }

        [TestCase("")]
        [TestCase("Name='' ")]
        [TestCase("Name='   ' ")]
        public void SchemaRejectsMissingOrEmptyName(string attribute)
        {
            var document = XDocument.Parse("<Package Name='Test' xmlns='http://opentap.io/schemas/package'>" +
                                           $"<IgnoreDependencyConflict {attribute}/></Package>");
            Assert.Throws<XmlSchemaValidationException>(() => document.Validate(PackageDef.GetXmlSchema(), null));
        }

        [Test]
        public void EmptyListDoesNotAddXmlElement()
        {
            using var output = new MemoryStream();
            new PackageDef { Name = "Test" }.SaveTo(output);
            Assert.IsFalse(Encoding.UTF8.GetString(output.ToArray()).Contains("IgnoreDependencyConflict"));
        }
    }

    [TestFixture]
    [NonParallelizable] // Changes the current directory.
    public class IgnoreDependencyConflictResolutionTests
    {
        const string ConflictingName = "Conflicting.Dependency";
        const string InstalledConflicting = "Installed/Conflicting.Dependency.dll";
        const string LocalConflicting = "Local/Conflicting.Dependency.dll";

        string previousDirectory;
        string directory;
        List<AssemblyData> assemblies;

        [SetUp]
        public void SetUp()
        {
            previousDirectory = Directory.GetCurrentDirectory();
            directory = Path.Combine(Path.GetTempPath(), "IgnoreDependencyConflict-" + Guid.NewGuid());
            Directory.CreateDirectory(directory);
            Directory.SetCurrentDirectory(directory);

            // The plugin depends on version 2 of an assembly, while an installed package provides version 1.
            WriteAssembly(InstalledConflicting, ConflictingName, 1);
            WriteAssembly(LocalConflicting, ConflictingName, 2);
            WriteAssembly("Plugin.dll", "Plugin", 1);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.SetCurrentDirectory(previousDirectory);
            Directory.Delete(directory, true);
        }

        [Test]
        public void ConflictFailsWhenNotIgnored()
        {
            SaveInstalledPackage("Provider", InstalledConflicting);
            AssertConflictError(CreatePackage());
        }

        [Test]
        public void ConflictFailsWhenOnlyUnrelatedAssemblyIsIgnored()
        {
            SaveInstalledPackage("Provider", InstalledConflicting);
            AssertConflictError(CreatePackage("Unrelated.Assembly"));
        }

        [Test]
        public void IgnoredConflictBundlesLocalVersion()
        {
            SaveInstalledPackage("Provider", InstalledConflicting);
            var package = CreatePackage(ConflictingName);

            FindDependencies(package);

            Assert.IsFalse(HasDependency(package, "Provider"));
            AssertBundlesLocalVersion(package);
            AssertCreatesPackage(package);
        }

        [Test]
        public void IgnoredConflictNameIsCaseInsensitive()
        {
            SaveInstalledPackage("Provider", InstalledConflicting);
            var package = CreatePackage(ConflictingName.ToLowerInvariant());

            FindDependencies(package);

            Assert.IsFalse(HasDependency(package, "Provider"));
            AssertBundlesLocalVersion(package);
            AssertCreatesPackage(package);
        }

        [Test]
        public void IgnoredConflictKeepsDependencyOnProviderOfOtherAssemblies()
        {
            WriteAssembly("Installed/Shared.Dependency.dll", "Shared.Dependency", 1);
            SaveInstalledPackage("Provider", InstalledConflicting, "Installed/Shared.Dependency.dll");
            var package = CreatePackage(ConflictingName);
            package.Files[0].DependentAssemblies.Add(assemblies.Single(a => a.Name == "Shared.Dependency"));

            FindDependencies(package);

            Assert.IsTrue(HasDependency(package, "Provider"));
            AssertBundlesLocalVersion(package);
            AssertCreatesPackage(package);
        }

        [Test]
        public void IgnoredConflictPrefersCompatibleInstalledPackageOverBundling()
        {
            SaveInstalledPackage("Provider", InstalledConflicting);
            SaveInstalledPackage("CompatibleProvider", LocalConflicting);
            var package = CreatePackage(ConflictingName);

            FindDependencies(package);

            Assert.IsFalse(HasDependency(package, "Provider"));
            Assert.IsTrue(HasDependency(package, "CompatibleProvider"));
            Assert.IsEmpty(BundledConflictingFiles(package));
            AssertCreatesPackage(package);
        }

        /// <summary> Creates a package whose plugin depends on the local (version 2) conflicting assembly. </summary>
        PackageDef CreatePackage(params string[] ignoredConflicts)
        {
            var searcher = new PluginSearcher();
            searcher.Search(directory);
            assemblies = searcher.Assemblies.ToList();

            var package = new PackageDef { Name = "Test", Version = SemanticVersion.Parse("1.0.0") };
            package.AddFile("Plugin.dll");
            package.Files[0].DependentAssemblies.Add(assemblies.Single(a => a.Name == ConflictingName && a.Version.Major == 2));
            package.IgnoredDependencyConflicts.AddRange(ignoredConflicts);
            return package;
        }

        void FindDependencies(PackageDef package) => package.findDependencies(new List<string>(), assemblies);

        void AssertConflictError(PackageDef package)
        {
            var exception = Assert.Throws<ExitCodeException>(() => FindDependencies(package));
            Assert.AreEqual((int)PackageExitCodes.AssemblyDependencyError, exception.ExitCode);
            StringAssert.Contains("<IgnoreDependencyConflict Name=\"Conflicting.Dependency\"/>", exception.Message);
        }

        static bool HasDependency(PackageDef package, string name) => package.Dependencies.Any(d => d.Name == name);

        static List<PackageFile> BundledConflictingFiles(PackageDef package) =>
            package.Files.Where(f => f.RelativeDestinationPath.StartsWith("Dependencies/Conflicting.Dependency.")).ToList();

        static void AssertBundlesLocalVersion(PackageDef package)
        {
            var bundled = BundledConflictingFiles(package);
            Assert.AreEqual(1, bundled.Count);
            StringAssert.Contains("Conflicting.Dependency.2.0.0.0/", bundled[0].RelativeDestinationPath);
            Assert.IsTrue(File.Exists(bundled[0].FileName));
        }

        /// <summary> Verifies the result is usable by package creation and survives archive serialization. </summary>
        static void AssertCreatesPackage(PackageDef package)
        {
            using (var stream = new FileStream("Test.TapPackage", FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
                package.CreatePackage(stream);
            var created = PackageDef.FromPackage("Test.TapPackage");
            CollectionAssert.AreEqual(package.IgnoredDependencyConflicts, created.IgnoredDependencyConflicts);
            Assert.AreEqual(package.Files.Count, created.Files.Count);
        }

        static void SaveInstalledPackage(string name, params string[] files)
        {
            var package = new PackageDef { Name = name, Version = SemanticVersion.Parse("1.0.0") };
            foreach (var file in files)
                package.AddFile(file);
            var path = Path.Combine("Packages", name);
            Directory.CreateDirectory(path);
            using var stream = File.Create(Path.Combine(path, "package.xml"));
            package.SaveTo(stream);
        }

        static void WriteAssembly(string path, string name, int major)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, new Version(major, 0, 0, 0)), name, ModuleKind.Dll);
            assembly.Write(path);
        }
    }
}
