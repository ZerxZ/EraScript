using System.Globalization;
using EraScript.Ast;
using EraScript.Diagnostics;
using EraScript.Parsing;
using EraScript.Runtime.Abstractions;
using DialogueCue = EraScript.Parsing.ErkKojoParser.DialogueCue;

namespace EraScript.Visual;

public static partial class ErkVisualCodec
{
    private sealed partial class RouteWalker
    {
        private Dictionary<string, object> _bindings = new(StringComparer.Ordinal);
        internal Dictionary<string, object> StoryState { get; } = new(StringComparer.Ordinal);

        internal void InitializeState(IReadOnlyDictionary<string, object>? snapshot)
        {
            if (snapshot != null)
                foreach (var (key, value) in snapshot) StoryState[key] = EraStoryState.Scalar(key, value);
            foreach (var state in _doc.States)
            {
                var value = _globals.GetValueOrDefault(state.Name, StoryState.GetValueOrDefault(state.Name, state.DefaultValue));
                if (value == null || !EraStoryState.Compatible(state.DefaultValue, value))
                    throw new ArgumentException($"状态 {state.Name} 的类型与初值不符。");
                StoryState[state.Name] = value;
                _globals.Remove(state.Name);
            }
        }

        // 跨段调用会切换局部环境，返回时调用方也必须看到被调方对共享进度的修改。
        private void RefreshState()
        {
            foreach (var state in _doc.States) Bind(state.Name, StoryState[state.Name]);
        }

        // 仅恢复本块 @LET 遮蔽的值。@SET 对外层变量的修改要保留到调用结束。
        private bool Walk(List<ErkVisualBlock> blocks, DialogueCue? parent, int depth)
        {
            var shadowed = new Dictionary<string, object?>(StringComparer.Ordinal);
            bool ended = WalkBody(blocks, parent, depth, 0, shadowed);
            foreach (var (name, previous) in shadowed)
            {
                if (previous != null) Bind(name, previous);
                else
                {
                    _bindings.Remove(name);
                    _parameters.Remove(name);
                    if (_globals.TryGetValue(name, out var global)) _constants.RegisterConst(name, global);
                    else _constants.RemoveConst(name);
                }
            }
            return ended;
        }

        private bool ApplyLocal(int line, bool declaration, string source, Dictionary<string, object?>? shadowed)
        {
            var span = new SourceSpan(_doc.FilePath, line, 1, 1);
            var statement = ErkKojoParser.ReadLocalStatement(declaration, source, span, []);
            string name;
            EraExpr expression;
            switch (statement)
            {
                case VarDeclStmt variable:
                    name = variable.Name;
                    expression = variable.Initializer;
                    shadowed?.TryAdd(name, _bindings.GetValueOrDefault(name));
                    break;
                case ExprStmt { Expression: AssignExpr { Target: IdentExpr id, Value: var value } }
                    when _bindings.ContainsKey(id.Name):
                    name = id.Name;
                    expression = value;
                    break;
                default: return false;
            }
            if (!_constants.TryEvaluate(expression, out var scalar) || scalar is not (bool or long or double or string))
                return false;
            if (_doc.States.Any(s => s.Name == name))
            {
                if (scalar is double n && !double.IsFinite(n) || !EraStoryState.Compatible(StoryState[name], scalar)) return false;
                StoryState[name] = scalar;
            }
            Bind(name, scalar);
            return true;
        }

        private void Bind(string name, object value)
        {
            _bindings[name] = value;
            _constants.RegisterConst(name, value);
            _parameters[name] = Format(value);
        }

        private static string Format(object value) => value is bool flag ? (flag ? "true" : "false")
            : Convert.ToString(value, CultureInfo.InvariantCulture)!;
    }
}
