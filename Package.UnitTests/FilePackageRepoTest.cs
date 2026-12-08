using NUnit.Framework;
namespace OpenTap.Package.UnitTests
{
    [TestFixture]
    public class FilePackageRepoTest
    {
        [TestCase("\\")] // this might be C or D or ... depending on the current drive.
        [TestCase("/")]
        public void TestRootFileSystemPath(string okPath)
        {
            // A bug previously caused this to crash.
            Assert.DoesNotThrow(() => new FilePackageRepository(okPath));
        }

        [Platform("Win")] // Drive letters only exist on Windows.
        [TestCase("C:\\", "C:\\")]
        [TestCase("C:", "C:\\")]
        [TestCase("D:", "D:\\")]
        [TestCase("D:\\", "D:\\")]
        public void TestRootDriveFileSystemPath(string okPath, string expectedPath)
        {
            var repo = new FilePackageRepository(okPath);
            Assert.AreEqual(expectedPath, repo.AbsolutePath);
        }
    }
}
