using EraScript.Ast;

namespace EraScript.Semantics;

public sealed partial class EraTypeChecker
{
    private sealed record SymbolInfo(string Name, EraType Type, bool IsConst);

    private sealed class Scope(Scope? parent, CatalogReads? reads = null)
    {
        private readonly Dictionary<string, SymbolInfo> _symbols = new(StringComparer.Ordinal);
        private Scope? Parent { get; } = parent;
        private List<(UsingStmt Stmt, EraType TargetType)>? _usings;

        public void AddUsing(UsingStmt statement, EraType target) => (_usings ??= []).Add((statement, target));

        public void Define(string name, EraType type, bool isConst = false) =>
            _symbols[name] = new SymbolInfo(name, type, isConst);

        public bool UpdateExisting(string name, EraType newType)
        {
            if (_symbols.TryGetValue(name, out var existing))
            {
                _symbols[name] = existing with { Type = newType };
                return true;
            }

            return Parent?.UpdateExisting(name, newType) ?? false;
        }

        public SymbolInfo? Lookup(string name)
        {
            // 只有全局作用域带有读取记录，局部变量不会产生项目依赖。
            reads?.Globals.Add(name);
            return _symbols.TryGetValue(name, out var symbol) ? symbol : Parent?.Lookup(name);
        }

        public IReadOnlyDictionary<string, EraType> SnapshotLocalTypes() =>
            _symbols.ToDictionary(kv => kv.Key, kv => kv.Value.Type, StringComparer.Ordinal);

        public IEnumerable<(UsingStmt Stmt, EraType TargetType)> EnumerateUsings()
        {
            for (Scope? scope = this; scope is not null; scope = scope.Parent)
            {
                if (scope._usings is null) continue;
                foreach (var binding in scope._usings) yield return binding;
            }
        }
    }
}
