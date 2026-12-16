using System.Diagnostics.CodeAnalysis;
using EraScript.CodeGen;

namespace EraScript.Compilation;

internal readonly record struct CompilationCacheKey(string FilePath, long CatalogVersion, EraEmitOptions Emission,
    bool StrictFileSeparation, string Diagnostics, string SourceHash);

/// <summary>按最近访问顺序保留成功的编译结果。锁仅保护字典和访问顺序，源码哈希和编译在锁外完成。</summary>
internal sealed class CompilationCache
{
    private readonly record struct Entry(CompilationCacheKey Key, EraCompileResult Result, long Bytes);

    private readonly Lock _gate = new();
    private readonly Dictionary<CompilationCacheKey, LinkedListNode<Entry>> _entries = [];
    private readonly LinkedList<Entry> _recent = [];
    private int _capacity = 256;
    private long _byteCapacity = 64L * 1024 * 1024;
    private long _estimatedBytes;

    public bool Enabled => Capacity > 0 && ByteCapacity > 0;

    public long ByteCapacity
    {
        get => Volatile.Read(ref _byteCapacity);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            lock (_gate)
            {
                Volatile.Write(ref _byteCapacity, value);
                Trim();
            }
        }
    }

    public long EstimatedBytes
    {
        get { lock (_gate) return _estimatedBytes; }
    }

    public int Capacity
    {
        get => Volatile.Read(ref _capacity);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            lock (_gate)
            {
                Volatile.Write(ref _capacity, value);
                Trim();
            }
        }
    }

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public bool TryGet(CompilationCacheKey key, [NotNullWhen(true)] out EraCompileResult? result)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                result = null;
                return false;
            }

            Touch(node);
            result = node.Value.Result;
            return true;
        }
    }

    // 用输入长度近似语法树规模，给映射、诊断和翻译条目分配固定权重。
    // 不遍历可能共享的对象图，估值只用于控制淘汰顺序和容量。
    private static long EstimateBytes(CompilationCacheKey key, EraCompileResult result, int sourceLength) =>
        512L + 2L * ((long)sourceLength + result.LuaCode.Length + key.FilePath.Length + key.Diagnostics.Length + key.SourceHash.Length)
        + 64L * (result.SourceMap.LineMappings.Count + (long)result.SourceMap.IdentifierMappings.Count)
        + 128L * (result.Diagnostics.Count + (long)result.ParaTranzEntries.Count);

    public void Store(CompilationCacheKey key, EraCompileResult result, int sourceLength)
    {
        long bytes = EstimateBytes(key, result, sourceLength);
        lock (_gate)
        {
            // 超出整个预算的结果直接交给调用方，保留已有的热点条目。
            if (_capacity == 0 || bytes > _byteCapacity) return;
            if (_entries.TryGetValue(key, out var node))
            {
                Touch(node);
                return;
            }
            _entries.Add(key, _recent.AddFirst(new Entry(key, result, bytes)));
            _estimatedBytes += bytes;
            Trim();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _recent.Clear();
            _estimatedBytes = 0;
        }
    }

    private void Touch(LinkedListNode<Entry> node)
    {
        if (node == _recent.First) return;
        _recent.Remove(node);
        _recent.AddFirst(node);
    }

    private void Trim()
    {
        while (_entries.Count > _capacity || _estimatedBytes > _byteCapacity)
        {
            var oldest = _recent.Last!.Value;
            _entries.Remove(oldest.Key);
            _estimatedBytes -= oldest.Bytes;
            _recent.RemoveLast();
        }
    }
}
