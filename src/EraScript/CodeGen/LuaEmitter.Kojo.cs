using EraScript.Ast;

namespace EraScript.CodeGen;

public sealed partial class LuaEmitter
{
    private void EmitStoryState(KojoStateDecl state)
    {
        string key = Quote(state.Name);
        WriteLine($"__era_erk_define({key}, {EmitExpr(state.Initializer)})", state.Span);
        // 读写都经过同一个绑定。恢复快照时替换表，已经注册的段落仍能看见新值。
        _identRedirectScopes.Peek()[state.Name] = $"__era_erk_state[{key}]";
    }

    private IEnumerable<EraDecl> BindKojoSections(EraScriptFile file)
    {
        var declarations = file.Declarations;
        // 先建立文件私有绑定，避免后文段落被闭包捕获为全局变量。
        foreach (var fn in declarations.OfType<FunctionDecl>())
            EmitLocalBinding(fn.Name, "nil", false, fn.Span);

        // 片段库没有顶层脚本。先绑定导入名，前面的段落也能捕获文件末尾导入的片段。
        static bool FragmentImport(EraDecl decl) => decl is ImportDecl { IsFragmentImport: true };
        foreach (var import in declarations.Where(FragmentImport)) yield return import;

        // 保留导入与开场变量，在线性剧本第一条演出指令之前装好余下段落。
        int start = 0;
        while (start < declarations.Count && declarations[start] is not TopLevelStmtDecl
               { Statement: not VarDeclStmt })
        {
            var declaration = declarations[start++];
            // 开场的第一条指令也可能是菜单、随机抽取或带副作用的变量初始化。
            // 保留局部绑定位置，让后面的函数仍能捕获它，但在标签关闭时不求值。
            if (file.KojoFileTags.Count > 0 && declaration is TopLevelStmtDecl { Statement: VarDeclStmt variable } top)
            {
                var span = variable.Span;
                var init = new ConditionalExpr(new EventTagCheckExpr(file.KojoFileTags, span),
                    variable.Initializer, new NullLiteralExpr(span), span);
                declaration = top with { Statement = variable with { Initializer = init } };
            }
            if (!FragmentImport(declaration)) yield return declaration;
        }

        var remaining = declarations.Skip(start);
        foreach (var decl in remaining.OfType<FunctionDecl>()) yield return decl;
        // 关闭文件只跳过开场。已注册的钩子和片段在调用时重查标签，允许在游戏内切换。
        if (file.KojoFileTags.Count > 0 && start < declarations.Count)
            WriteLine($"if not {EmitEventTagCheck(file.KojoFileTags)} then return end", declarations[start].Span);
        foreach (var decl in remaining.Where(d => d is not FunctionDecl && !FragmentImport(d))) yield return decl;
    }

    private string? _kojoChoiceHandler;

    private void EmitKojoChoiceHandler()
    {
        // 每个含选项的文件只生成一次。保留 ask 的词法绑定，条件在构造 options 时求值。
        _kojoChoiceHandler = NextTemp("__era_choose");
        WriteLine($"local function {_kojoChoiceHandler}(options, ask)");
        // 在宿主拿到可变的选项表之前记录可选 ID。
        const string body = """
              local visible, allowed = {}, {}
              local enabled = false
              for i = 1, #options do
                local option = options[i]
                if option.when then
                  visible[#visible+1] = option
                  if not option.lock then
                    allowed[option.id] = true
                    enabled = true
                  end
                end
              end
              if not enabled then return nil end
              local picked = ask(visible)
              if allowed[picked] then return picked end
              return nil
            end
            """;
        foreach (string line in body.ReplaceLineEndings("\n").Split('\n')) WriteLine(line);
    }

    private string EmitKojoChoice(CallExpr call) =>
        $"{_kojoChoiceHandler}({EmitExpr(call.Arguments[0].Value)}, {EmitExpr(call.Callee)})";
}
