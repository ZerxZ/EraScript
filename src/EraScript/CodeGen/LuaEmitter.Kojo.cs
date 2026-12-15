using EraScript.Ast;

namespace EraScript.CodeGen;

public sealed partial class LuaEmitter
{
    private IEnumerable<EraDecl> BindKojoSections(IReadOnlyList<EraDecl> declarations)
    {
        // 先建立文件私有绑定，避免后文段落被闭包捕获为全局变量。
        foreach (var fn in declarations.OfType<FunctionDecl>())
            EmitLocalBinding(fn.Name, "nil", false, fn.Span);

        // 保留导入与开场变量，在线性剧本第一条演出指令之前装好余下段落。
        int start = 0;
        while (start < declarations.Count && declarations[start] is not TopLevelStmtDecl
               { Statement: not VarDeclStmt })
            yield return declarations[start++];

        var remaining = declarations.Skip(start);
        foreach (var decl in remaining.OfType<FunctionDecl>()) yield return decl;
        foreach (var decl in remaining.Where(d => d is not FunctionDecl)) yield return decl;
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
