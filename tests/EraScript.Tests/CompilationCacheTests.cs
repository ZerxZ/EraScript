using Xunit;

namespace EraScript.Tests;

public sealed class CompilationCacheTests
{
    [Fact]
    public void ByteBudgetRespectsRecencyAndBypassesOversizeResultsWithoutEvictingHotEntries()
    {
        var compiler = new EraCompiler();
        Assert.Equal(64L * 1024 * 1024, compiler.CacheByteCapacity);
        var first = compiler.Compile("return 1");
        long one = compiler.EstimatedCacheBytes;
        Assert.True(one > 0);
        var second = compiler.Compile("return 2");
        Assert.Equal(2 * one, compiler.EstimatedCacheBytes);
        Assert.Same(first, compiler.Compile("return 1"));
        compiler.CacheByteCapacity = one;
        Assert.Equal(1, compiler.CacheEntryCount);
        Assert.Same(first, compiler.Compile("return 1"));
        string large = "return \"" + new string('梅', 8192) + "\"";
        var oversized = compiler.Compile(large);
        Assert.True(oversized.Success);
        Assert.NotSame(oversized, compiler.Compile(large));
        Assert.Same(first, compiler.Compile("return 1"));
        Assert.NotSame(second, compiler.Compile("return 2"));
        Assert.NotSame(first, compiler.Compile("return 1"));
        Assert.Equal(one, compiler.EstimatedCacheBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => compiler.CacheByteCapacity = -1);
        Assert.Equal(one, compiler.CacheByteCapacity);
        compiler.CacheByteCapacity = 0;
        Assert.NotSame(compiler.Compile("return 1"), compiler.Compile("return 1"));
        Assert.Equal(0, compiler.CacheEntryCount);
        Assert.Equal(0, compiler.EstimatedCacheBytes);
        compiler.CacheByteCapacity = one;
        Assert.Same(compiler.Compile("return 1"), compiler.Compile("return 1"));
        compiler.ClearCache();
        Assert.Equal(0, compiler.EstimatedCacheBytes);
        Assert.Equal(one, compiler.CacheByteCapacity);
    }

    [Fact]
    public void ConcurrentEntriesAndResizingKeepByteAccountingConsistent()
    {
        var compiler = new EraCompiler();
        compiler.Compile("return 100");
        long one = compiler.EstimatedCacheBytes;
        Parallel.For(0, 512, i =>
        {
            if (i % 7 == 0) compiler.CacheByteCapacity = one * (i % 13);
            Assert.True(compiler.Compile($"return {100 + i % 45}").Success);
        });
        compiler.CacheByteCapacity = 3 * one;
        for (int i = 0; i < 10; i++) compiler.Compile($"return {100 + i}");
        Assert.Equal(3, compiler.CacheEntryCount);
        Assert.Equal(3 * one, compiler.EstimatedCacheBytes);
        compiler.CacheCapacity = 1;
        Assert.Equal(one, compiler.EstimatedCacheBytes);
    }

    [Fact]
    public void ReadsRefreshRecencyAndShrinkingImmediatelyEvictsOlderVersions()
    {
        var compiler = new EraCompiler();
        Assert.Equal(256, compiler.CacheCapacity);
        compiler.CacheCapacity = 2;
        var first = compiler.Compile("return 1");
        var second = compiler.Compile("return 2");
        Assert.Same(first, compiler.Compile("return 1"));
        var third = compiler.Compile("return 3");
        Assert.Equal(2, compiler.CacheEntryCount);
        Assert.Same(first, compiler.Compile("return 1"));
        Assert.NotSame(second, compiler.Compile("return 2"));
        compiler.CacheCapacity = 1;
        Assert.Equal(1, compiler.CacheEntryCount);
        Assert.NotSame(third, compiler.Compile("return 3"));
        compiler.ClearCache();
        Assert.Equal(0, compiler.CacheEntryCount);
        Assert.Equal(1, compiler.CacheCapacity);
    }

    [Fact]
    public void DisabledFailedAndBypassedCompilationsDoNotConsumeSlots()
    {
        var compiler = new EraCompiler { CacheCapacity = 1 };
        var cached = compiler.Compile("return 1");
        Assert.False(compiler.Compile("let broken =").Success);
        Assert.NotSame(cached, compiler.Compile("return 1", useCache: false));
        Assert.True(compiler.Compile("return 2", useCache: false).Success);
        Assert.Same(cached, compiler.Compile("return 1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => compiler.CacheCapacity = -1);
        Assert.Equal(1, compiler.CacheCapacity);
        compiler.CacheCapacity = 0;
        Assert.Equal(0, compiler.CacheEntryCount);
        var uncached = compiler.Compile("return 1");
        Assert.NotSame(cached, uncached);
        Assert.NotSame(uncached, compiler.Compile("return 1"));
        Assert.Equal(0, compiler.CacheEntryCount);
        compiler.CacheCapacity = 2;
        Assert.Same(compiler.Compile("return 1"), compiler.Compile("return 1"));
    }

    [Fact]
    public void ConcurrentReadersAndWritersKeepOnlyBoundedSuccessfulResults()
    {
        var compiler = new EraCompiler { CacheCapacity = 8 };
        Parallel.For(0, 256, i =>
        {
            string source = $"return {i % 31}";
            var result = compiler.Compile(source);
            Assert.True(result.Success);
            Assert.Contains(source, result.LuaCode);
            Assert.InRange(compiler.CacheEntryCount, 1, 8);
        });
        Assert.Equal(8, compiler.CacheEntryCount);
        compiler.CacheCapacity = 3;
        Assert.Equal(3, compiler.CacheEntryCount);
    }
}
