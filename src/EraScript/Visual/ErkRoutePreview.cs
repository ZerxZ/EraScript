using System.Globalization;
using EraScript.Ast;
using EraScript.Attributes;
using EraScript.Diagnostics;
using EraScript.Kojo;
using EraScript.Parsing;
using EraScript.Semantics;
using DialogueCue = EraScript.Parsing.ErkKojoParser.DialogueCue;

namespace EraScript.Visual;

public enum ErkPreviewStop { End, Choice, InvalidChoice, UnknownCondition, Unsupported, Limit, Filtered }

public sealed record ErkPreviewLine(int Line, string? Speaker, string? Expression, string Text)
{
    public string FilePath { get; init; } = "";
    public IReadOnlyList<EraInlineAction> Actions { get; init; } = [];
}

/// <summary>一行对应一个串行步骤，同一并行组里的动作共享起点。</summary>
public sealed record ErkTimelineEntry(string FilePath, int Line, string? Speaker, EraDialogueStep Step)
{
    public double Duration => Step.StageActions.Select(a => a.Cue?.Seconds ?? 0).DefaultIfEmpty(Step.Seconds).Max();
}

public sealed record ErkRoutePreview(
    IReadOnlyList<ErkPreviewLine> Lines, IReadOnlyList<EraChoice> Choices,
    ErkPreviewStop Stop, int Line, string? Detail)
{
    public string? StopFilePath { get; init; }
    public IReadOnlyDictionary<string, object> StoryState { get; init; } = new Dictionary<string, object>();
    public IReadOnlyList<ErkTimelineEntry> Timeline { get; init; } = [];
    public IReadOnlyList<ErkPreviewBranch> Branches { get; init; } = [];
}

public static partial class ErkVisualCodec
{
    /// <summary>按给定常量和选项 ID 预览一条路线。未知条件保留为停点，不启动 VM。</summary>
    public static ErkRoutePreview PreviewRoute(ErkVisualDocument doc, string? section = null,
        IReadOnlyDictionary<string, object?>? values = null, IEnumerable<string>? picks = null, int seed = 0,
        IReadOnlyDictionary<string, object>? storyState = null, EraEventFilter? eventFilter = null)
    {
        var walker = new RouteWalker(doc, values, picks, seed, eventFilter ?? new());
        walker.InitializeState(storyState);
        return walker.Preview(section) with
        {
            Timeline = walker.Timeline.AsReadOnly(),
            StoryState = walker.StoryState.AsReadOnly(),
            Branches = walker.Trace.Describe(doc)
        };
    }

    private sealed partial class RouteWalker
    {
        private ErkVisualDocument _doc;
        private readonly EraKojoCatalog _rules;
        private readonly EraDialoguePlanner _planner;
        internal List<ErkTimelineEntry> Timeline { get; } = [];
        internal ErkBranchTrace Trace { get; } = new();
        private readonly Dictionary<string, object?> _globals = new(StringComparer.Ordinal);
        private ComptimeEvaluator _constants = new();
        private Dictionary<string, string> _parameters = new(StringComparer.Ordinal);
        private readonly Queue<string> _picks;
        private readonly List<ErkPreviewLine> _lines = [];
        private int _budget = 10000;
        private ErkRoutePreview? _stop;
        private string? _jump;
        private EraKojoDirectiveKind? _loopControl;

        private readonly EraEventFilter _eventFilter;

        internal RouteWalker(ErkVisualDocument doc, IReadOnlyDictionary<string, object?>? values,
            IEnumerable<string>? picks, int seed, EraEventFilter eventFilter)
        {
            _eventFilter = eventFilter;
            _random = new Random(seed);
            _doc = doc;
            _rules = doc.SourceCatalog?.KojoCatalog ?? EraBuiltInKojo.DefaultCatalog;
            _planner = new(_rules);
            _picks = new(picks ?? []);
            if (values is null) return;
            foreach (var (name, value) in values)
            {
                object? scalar = value switch
                {
                    int i => (long)i,
                    double n when double.IsFinite(n) => n,
                    null or bool or string or long => value,
                    _ => throw new ArgumentException($"预览变量 {name} 需要标量。", nameof(values))
                };
                _globals[name] = scalar;
                _constants.RegisterConst(name, scalar);
            }
        }

        internal ErkRoutePreview Preview(string? name)
        {
            if (!_eventFilter.Allows(_doc.FileTags))
                return Filtered(_doc.FilePath, _doc.FileTags, 1);
            var start = name is null
                ? _doc.Sections.FirstOrDefault(s => !s.IsFragment) ?? _doc.Sections.FirstOrDefault()
                : FindSection(name);
            if (start is null) throw new ArgumentException($"未找到 @KOJO 段落 {name}。");
            if (!_eventFilter.Allows(start.EventTags))
                return Filtered(start.Name, start.EventTags, start.StartLine);
            if (!EnterSection(start, null, 0))
                _stop = new(_lines, [], ErkPreviewStop.Unsupported, start.StartLine, $"请为 {start.Name} 提供标量参数");
            return _stop ?? (_picks.TryPeek(out var unused)
                ? new(_lines, [], ErkPreviewStop.InvalidChoice, start.StartLine, unused)
                : new(_lines, [], ErkPreviewStop.End, 0, null));
        }

        private ErkRoutePreview Filtered(string name, IReadOnlyList<string> tags, int line)
        {
            var disabled = tags.Where(tag => !_eventFilter.IsEnabled(tag));
            return new(_lines, [], ErkPreviewStop.Filtered, line,
                $"已跳过 {name}，关闭的标签为 {string.Join("、", disabled)}。");
        }

        private ErkVisualSection? FindSection(string name) => _doc.Sections.FirstOrDefault(s => s.Name == name);

        // true 表示结束本段，内层 @RETURN 穿过发言块和条件块，@CALL 只返回到调用点。
        private bool WalkBody(List<ErkVisualBlock> blocks, DialogueCue? parent, int depth,
            int start, Dictionary<string, object?>? shadowed)
        {
            for (int i = start; i < blocks.Count; i++)
            {
                var block = blocks[i];
                if (--_budget < 0 || depth >= 64)
                {
                    _stop = new(_lines, [], ErkPreviewStop.Limit, block.Line, "预览嵌套过深或步骤过多");
                    return true;
                }
                switch (block.Kind)
                {
                    case "label":
                    case "comment": continue;
                    case "return": return true;
                    case "speaker":
                        if (Walk(block.Body ?? [], Voice(block, parent, _doc), depth + 1)) return true;
                        break;
                    case "dialogue":
                        var voice = Voice(block, parent, _doc);
                        AddLine(block, voice.Speaker, voice.Expression, Text(block.Text));
                        break;
                    case "narration":
                        if (block.Text?.StartsWith('@') == true) return Unsupported(block);
                        AddLine(block, null, null, Text(ErkKojoParser.NarrationText(block.Text ?? "")));
                        break;
                    case "while" when block.Branches is [var loop]:
                        if (WalkLoop(block, loop, parent, depth)) return true;
                        break;
                    case "condition":
                        Trace.Enter(block);
                        foreach (var branch in block.Branches ?? [])
                        {
                            bool match = Test(branch.Condition, branch.Line, true);
                            Trace.Record(block, branch.Id, _stop != null ? ErkBranchOutcome.Unknown :
                                match ? ErkBranchOutcome.Taken : ErkBranchOutcome.Rejected);
                            if (_stop is not null) return true;
                            if (!match) continue;
                            if (Walk(branch.Blocks, parent, depth + 1)) return true;
                            break;
                        }
                        break;
                    case "random":
                        if (Draw(block) is { } item && Walk(item.Blocks, parent, depth + 1)) return true;
                        break;
                    case "choice_group":
                        if (Select(block) is { } choice && Walk(choice.Blocks, parent, depth + 1)) return true;
                        break;
                    case "action":
                        string code = block.Code ?? "";
                        if (ErkKojoParser.IsBreakLine(_rules, code) || ErkKojoParser.IsContinueLine(_rules, code))
                        {
                            _loopControl = ErkKojoParser.IsBreakLine(_rules, code)
                                ? EraKojoDirectiveKind.BreakLoop : EraKojoDirectiveKind.ContinueLoop;
                            return true;
                        }
                        if (ErkKojoParser.TryReadLocal(_rules, code, out bool declaration, out string source))
                        {
                            if (!ApplyLocal(block.Line, declaration, source, shadowed)) return Unsupported(block);
                            break;
                        }
                        bool jump = _rules.TryStripDirective(code, EraKojoDirectiveKind.SectionJump, out var target);
                        if (!jump && !_rules.TryStripDirective(code, EraKojoDirectiveKind.SectionCall, out target))
                        {
                            if (_rules.TryMatchActionDirective(code, out var cmd, out var tail, out bool parenthesized))
                            {
                                AddDirection(block.Line, code, cmd, tail, parenthesized);
                                continue;
                            }
                            return Unsupported(block);
                        }
                        if (jump && target.StartsWith('#'))
                        {
                            _jump = target[1..];
                            return true;
                        }
                        var (expr, errors) = EraParser.ParseExpressionSnippet(
                            target.Contains('(') ? target : target + "()", _doc.FilePath, block.Line);
                        if (errors.Count != 0 || expr is not CallExpr { Callee: IdentExpr id } call ||
                            !CallSection(id.Name, call, depth + 1))
                            return Unsupported(block);
                        if (jump) return true;
                        break;
                    default: return Unsupported(block);
                }
                if (_stop is not null) return true;
            }
            return false;
        }

        private bool WalkLoop(ErkVisualBlock block, ErkConditionBranch loop, DialogueCue? parent, int depth)
        {
            while (true)
            {
                // 空循环也要占用预算。每次迭代由 Walk 建立新的局部变量作用域。
                if (--_budget < 0)
                {
                    _stop = new(_lines, [], ErkPreviewStop.Limit, block.Line, "循环超过预览步数上限");
                    return true;
                }
                Trace.Enter(block);
                bool run = Test(loop.Condition, loop.Line, false);
                Trace.Record(block, loop.Id, _stop != null ? ErkBranchOutcome.Unknown :
                    run ? ErkBranchOutcome.Taken : ErkBranchOutcome.Rejected);
                if (!run) return _stop != null;
                if (!Walk(loop.Blocks, parent, depth + 1)) continue;
                if (_loopControl == null) return true;
                bool leave = _loopControl == EraKojoDirectiveKind.BreakLoop;
                _loopControl = null;
                if (leave) return false;
            }
        }

        private bool CallSection(string name, CallExpr call, int depth)
        {
            var caller = _doc;
            if (_doc.Fragments.TryGetValue(name, out var library)) _doc = library;
            try { return FindSection(name) is { } section && EnterSection(section, call, depth); }
            finally
            {
                if (_stop is { StopFilePath: null }) _stop = _stop with { StopFilePath = _doc.FilePath };
                _doc = caller;
                RefreshState();
            }
        }

        // 实参在调用方求值，默认表达式只能看到全局量和被调方先前的参数。
        private bool EnterSection(ErkVisualSection section, CallExpr? call, int depth)
        {
            if (!_eventFilter.Allows(section.EventTags)) return true;
            var locals = new ComptimeEvaluator();
            foreach (var (key, value) in _globals) locals.RegisterConst(key, value);
            foreach (var state in _doc.States) locals.RegisterConst(state.Name, StoryState[state.Name]);
            var bindings = new Dictionary<string, object>(StringComparer.Ordinal);
            if (section.Parameters.Count != 0 || call?.Arguments.Count > 0)
            {
                var errors = new List<EraDiagnostic>();
                var at = new SourceSpan(_doc.FilePath, section.StartLine, 1, 1);
                var signature = ErkKojoParser.ParseParameters($"({string.Join(", ", section.Parameters)})", at, errors);
                if (errors.Count != 0) return false;
                List<EraCallArg> bound = [];
                if (call is not null && ErkKojoParser.BindArguments(signature, call.Arguments, call.Span, out bound) is not null)
                    return false;
                for (int i = 0; i < signature.Count; i++)
                {
                    var p = signature[i];
                    if (p.IsParams) return false;
                    object? value = null;
                    if (call is null) _globals.TryGetValue(p.Name, out value);
                    else if (i < bound.Count && !bound[i].UseDefault && !_constants.TryEvaluate(bound[i].Value, out value))
                        return false;
                    if (value is null && (p.DefaultValue is null || !locals.TryEvaluate(p.DefaultValue, out value)))
                        return false;
                    if (value is not (long or string or bool or double)) return false;
                    locals.RegisterConst(p.Name, value);
                    bindings[p.Name] = value;
                }
            }

            var caller = (_constants, _parameters, _bindings);
            _constants = locals;
            _bindings = bindings;
            _parameters = bindings.ToDictionary(pair => pair.Key, pair => Format(pair.Value), StringComparer.Ordinal);
            RefreshState();
            int index = 0;
            while (_stop is null)
            {
                WalkBody(section.Blocks, null, depth, index, null);
                if (_jump is not { } target) break;
                _jump = null;
                index = section.Blocks.FindIndex(b => b.Kind == "label" && b.Text == target);
                if (index >= 0) continue;
                _stop = new(_lines, [], ErkPreviewStop.Unsupported, section.StartLine, $"#{target}");
            }
            (_constants, _parameters, _bindings) = caller;
            return true;
        }

        private void AddDirection(int line, string code, EraKojoActionCommandDescriptor cmd, string tail, bool call)
        {
            // 带表达式的宿主调用按源码展示，绝不执行或猜测时长。
            string literal = !call && cmd.ArgumentStyle != EraKojoArgumentStyle.Script ? Text(code) : code;
            var actions = EraInlineAction.ReadGroup(_rules, literal);
            var step = new EraDialogueStep(EraDialogueStepKind.Stage, literal) { Action = actions is [var one] ? one : null };
            if (!call && cmd.StageEffect == EraKojoStageEffect.Wait && double.TryParse(tail, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out double seconds) && double.IsFinite(seconds))
                step = new(EraDialogueStepKind.Delay, code, seconds);
            if (!call && cmd.StageEffect == EraKojoStageEffect.Pause) step = new(EraDialogueStepKind.Confirm, code);
            Timeline.Add(new(_doc.FilePath, line, null, step));
        }

        private void AddLine(ErkVisualBlock block, string? actor, string? expression, string text)
        {
            int line = block.Line;
            var plan = _planner.Plan(text, ErkKojoParser.PreviewFields(_rules, block.DialogueOptions));
            actor = plan.DisplayName ?? actor;
            foreach (var step in plan.Steps) Timeline.Add(new(_doc.FilePath, line, actor, step));
            if (!text.Contains("[@", StringComparison.Ordinal))
            {
                _lines.Add(new(line, actor, expression, text) { FilePath = _doc.FilePath });
                return;
            }
            var actions = new List<EraInlineAction>();
            string visible = EraInlineAction.Project(text, _rules, (_, action) => actions.Add(action));
            _lines.Add(new(line, actor, expression, visible) { Actions = actions, FilePath = _doc.FilePath });
        }

        private string Text(string? text) => KojoTextTemplate.Preview(text ?? "", _doc.Texts, _parameters);

        private bool Unsupported(ErkVisualBlock block)
        {
            _stop = new(_lines, [], ErkPreviewStop.Unsupported, block.Line, block.Code ?? block.Text);
            return true;
        }

        private bool Test(string? condition, int line, bool fallback)
        {
            if (condition is null) return fallback;
            var (expr, _) = EraParser.ParseExpressionSnippet(condition.TrimEnd(':'), _doc.FilePath, line);
            if (expr is not null && _constants.TryEvaluate(expr, out var value) && value is bool flag) return flag;
            _stop = new(_lines, [], ErkPreviewStop.UnknownCondition, line, condition);
            return false;
        }

        private ErkChoiceItem? Select(ErkVisualBlock block)
        {
            Trace.Enter(block);
            var menu = new List<EraChoice>();
            var enabled = new Dictionary<string, ErkChoiceItem>(StringComparer.Ordinal);
            int index = 0;
            foreach (var item in block.Choices ?? [])
            {
                index++;
                bool visible = ChoiceAllowed(item) && Test(item.When, item.Line, true);
                bool locked = visible && Test(item.Lock, item.Line, false);
                if (_stop is not null)
                {
                    Trace.Record(block, item.Id, ErkBranchOutcome.Unknown);
                    break;
                }
                if (!visible)
                {
                    Trace.Record(block, item.Id, ErkBranchOutcome.Hidden);
                    continue;
                }
                string id = ErkBranchTrace.ChoiceId(item, index);
                menu.Add(new(id, Text(item.Label), locked, item.Reason is null ? null : Text(item.Reason)));
                if (locked) Trace.Record(block, item.Id, ErkBranchOutcome.Locked);
                else enabled.Add(id, item);
            }

            string? selected = _stop == null && enabled.Count != 0 && _picks.TryDequeue(out var pick) ? pick : null;
            foreach (var (id, option) in enabled)
                Trace.Record(block, option.Id, id == selected ? ErkBranchOutcome.Taken : ErkBranchOutcome.Available);

            if (_stop is not null || enabled.Count == 0) return null;
            if (selected is null)
                _stop = new(_lines, menu, ErkPreviewStop.Choice, block.Line, null);
            else if (!enabled.TryGetValue(selected, out var match))
                _stop = new(_lines, menu, ErkPreviewStop.InvalidChoice, block.Line, selected);
            else return match;
            return null;
        }

        private bool ChoiceAllowed(ErkChoiceItem item)
        {
            if (item.TagsSource is null) return true;
            var (expr, errors) = EraParser.ParseExpressionSnippet(item.TagsSource, _doc.FilePath, item.Line);
            if (expr is not null && errors.Count == 0)
            {
                var diagnostics = new List<EraDiagnostic>();
                var tags = ContentTagSyntax.ReadEventTags(expr, diagnostics);
                if (diagnostics.Count == 0) return _eventFilter.Allows(tags);
            }
            _stop = new(_lines, [], ErkPreviewStop.Unsupported, item.Line, item.TagsSource);
            return false;
        }
    }
}
