using System.Security.Cryptography;

namespace Dydus.Windows.Tests;

public class UncachedFileTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4096)]
    [InlineData((1024 * 1024) - 1)]
    [InlineData(1024 * 1024)]
    [InlineData((2 * 1024 * 1024) + 513)]
    public void Hash_IsOfTheWholeFile_WhateverItsSize(int size)
    {
        string path = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        byte[] content = new byte[size];
        new Random(size).NextBytes(content);
        File.WriteAllBytes(path, content);
        try
        {
            Assert.Equal((Convert.ToHexStringLower(SHA256.HashData(content)), (long)size), UncachedFile.Hash(UncachedFile.Open(path), TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
