using System.Collections.Generic;
using NUnit.Framework;
using OpenTap.Package;

namespace OpenTap.Package.UnitTests
{
    public class ListExtensionsTest
    {
        [TestCase(new int[0], 1, -1, -1)]
        [TestCase(new[] { 1 }, 1, 0, 0)]
        [TestCase(new[] { 1 }, 0, -1, -1)]
        [TestCase(new[] { 1 }, 2, -1, -1)]
        [TestCase(new[] { 1, 2, 2, 2, 3 }, 2, 1, 3)]
        [TestCase(new[] { 1, 2, 2, 2, 3 }, 1, 0, 0)]
        [TestCase(new[] { 1, 2, 2, 2, 3 }, 3, 4, 4)]
        [TestCase(new[] { 2, 2, 2 }, 2, 0, 2)]
        [TestCase(new[] { 1, 3, 5 }, 4, -1, -1)]
        public void TestBinarySearchRange(int[] list, int item, int start, int stop)
        {
            Assert.AreEqual((start, stop), list.BinarySearchRange(item, Comparer<int>.Default));
        }
    }
}
