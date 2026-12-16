using System.Text;
using static EraScript.Generators.GeneratedLiterals;

namespace EraScript.Generators;

public sealed partial class EraConfigGenerator
{
    private static void EmitCreateConfigDescriptor(StringBuilder sb, ConfigTargetModel model)
    {
        sb.AppendLine("    private static global::EraScript.Config.EraConfigKindDescriptor CreateConfigDescriptor()");
        sb.AppendLine("    {");
        sb.AppendLine("        var fields = new global::System.Collections.Generic.Dictionary<string, global::EraScript.Config.EraConfigFieldDescriptor>(global::System.StringComparer.Ordinal);");
        sb.AppendLine("        var compositeVerbs = new global::System.Collections.Generic.Dictionary<string, global::EraScript.Config.EraConfigCompositeVerbDescriptor>(global::System.StringComparer.Ordinal);");
        sb.AppendLine("        var mapVerbs = new global::System.Collections.Generic.Dictionary<string, global::EraScript.Config.EraConfigMapVerbDescriptor>(global::System.StringComparer.Ordinal);");
        sb.AppendLine("        var verbs = new global::System.Collections.Generic.List<global::EraScript.Config.EraConfigVerbDescriptor>();");
        sb.AppendLine();

        var fieldTypeLookup = new Dictionary<string, string>(StringComparer.Ordinal);

        if (model.AllowExtends)
        {
            sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
            sb.AppendLine("            \"extends\",");
            sb.AppendLine("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { (\"base_key\", global::EraScript.Semantics.EraType.String, false) }, global::EraScript.Semantics.EraType.Void),");
            sb.AppendLine("            \"继承同类型基类实体配置\",");
            sb.AppendLine("            \"【.erc】继承同类型基类实体的全部字段与集合（如 `extends(\\\"base_key\\\")`），当前块可通过 `set_*` / `add_*` / `remove_*` 增量覆写。\",");
            sb.AppendLine("            \"extends(\\\"${1:base_key}\\\")\"));");
        }

        foreach (var f in model.Fields)
        {
            fieldTypeLookup[f.FieldKey] = f.EraTypeExpr;

            sb.Append("        fields[").Append(Quote(f.FieldKey)).Append("] = new global::EraScript.Config.EraConfigFieldDescriptor(")
                .Append(Quote(f.FieldKey)).Append(", ")
                .Append(f.EraTypeExpr).Append(", ")
                .Append(BoolLit(f.IsArray)).Append(", ")
                .Append(BoolLit(f.IsMap)).Append(", ")
                .Append(BoolLit(f.IsSymbolic)).Append(", ")
                .Append(BoolLit(f.RecurseSymbolicObject)).Append(", ")
                .Append(BoolLit(f.AllowRemoveVerb)).Append(", ")
                .Append(Quote(f.Description)).Append(")");
            var initializers = new List<string>();
            if (f.Constraints.Length > 0) initializers.Add(f.Constraints);
            if (f.Localized is bool localized) initializers.Add("Localized = " + BoolLit(localized));
            // 无约束的字符串标量允许数字版本号等已有写法。
            if (f.Reader.Length > 0 && (f.Hydration != FieldHydrationKind.Scalar || f.EraTypeExpr != EraString || f.Constraints.Length > 0))
                initializers.Add($"LiteralReader = nameof({AstReader}{f.Reader}), AcceptsLiteral = static value => {AstReader}{f.Reader}(value, out _)");
            if (initializers.Count > 0) sb.Append(" { ").Append(string.Join(", ", initializers)).Append(" }");
            sb.AppendLine(";");

            EmitFieldVerb(sb, model.Kind, f, "set_", f.Description, f.SetSnippet);
            if (f.IsArray)
            {
                EmitFieldVerb(sb, model.Kind, f, "add_", $"追加 {f.FieldKey} 列表项",
                    BuildListSnippet("add_" + f.FieldKey, f.EraTypeExpr, f.IsSymbolic));
                if (f.AllowRemoveVerb)
                    EmitFieldVerb(sb, model.Kind, f, "remove_", $"移除继承的 {f.FieldKey} 列表项",
                        BuildListSnippet("remove_" + f.FieldKey, f.EraTypeExpr, f.IsSymbolic));
            }

            foreach (string alias in f.Aliases)
                sb.AppendLine($"        fields[{Quote(alias)}] = fields[{Quote(f.FieldKey)}];");

            foreach (var mv in f.MapVerbs)
            {
                string targetCollection = "add_" + f.FieldKey;
                sb.Append("        mapVerbs[").Append(Quote(mv.VerbName)).Append("] = new global::EraScript.Config.EraConfigMapVerbDescriptor(")
                    .Append(Quote(mv.VerbName)).Append(", ")
                    .Append(Quote(targetCollection)).Append(", ")
                    .Append(Quote(mv.KeyParam)).Append(", ")
                    .Append(Quote(mv.ValueParam)).Append(", ")
                    .Append(mv.ValueEraTypeExpr).Append(", ")
                    .Append(BoolLit(mv.OptionalBoolDefault)).Append(", ")
                    .Append(BoolLit(mv.SymbolicValue)).Append(", ")
                    .Append(Quote(mv.Description)).AppendLine(");");

                sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
                sb.Append("            ").Append(Quote(mv.VerbName)).AppendLine(",");
                sb.Append("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { (")
                    .Append(Quote(mv.KeyParam)).Append(", global::EraScript.Semantics.EraType.String, false), (")
                    .Append(Quote(mv.ValueParam)).Append(", ").Append(mv.ValueEraTypeExpr).Append(", ").Append(BoolLit(mv.OptionalBoolDefault))
                    .AppendLine(") }, global::EraScript.Semantics.EraType.Void),");
                sb.Append("            ").Append(Quote(mv.Description)).AppendLine(",");
                sb.Append("            ").Append(Quote($"【.erc {model.Kind}】{mv.Description}")).AppendLine(",");
                sb.Append("            ").Append(Quote(mv.Snippet)).AppendLine("));");
            }
        }

        foreach (var cv in model.CompositeVerbs)
        {
            string targetsArrayExpr = "new string[] { " + string.Join(", ", cv.TargetFields.Select(Quote)) + " }";
            sb.Append("        compositeVerbs[").Append(Quote(cv.VerbName)).Append("] = new global::EraScript.Config.EraConfigCompositeVerbDescriptor(")
                .Append(Quote(cv.VerbName)).Append(", ")
                .Append(targetsArrayExpr).Append(", ")
                .Append(BoolLit(cv.SymbolicArgs)).Append(", ")
                .Append(Quote(cv.Description)).AppendLine(");");

            string paramTuples = string.Join(", ", cv.TargetFields.Select(tf =>
            {
                string tExpr = fieldTypeLookup.TryGetValue(tf, out var ft) ? ft : "global::EraScript.Semantics.EraType.Any";
                return $"({Quote(tf)}, {tExpr}, false)";
            }));

            sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
            sb.Append("            ").Append(Quote(cv.VerbName)).AppendLine(",");
            sb.Append("            new global::EraScript.Semantics.FunctionType(new (string, global::EraScript.Semantics.EraType, bool)[] { ").Append(paramTuples).AppendLine(" }, global::EraScript.Semantics.EraType.Void),");
            sb.Append("            ").Append(Quote(cv.Description)).AppendLine(",");
            sb.Append("            ").Append(Quote($"【.erc {model.Kind}】{cv.Description}")).AppendLine(",");
            sb.Append("            ").Append(Quote(cv.Snippet)).AppendLine("));");
        }

        string endVerb = model.Kind + "_end";
        sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
        sb.Append("            ").Append(Quote(endVerb)).AppendLine(",");
        sb.AppendLine("            new global::EraScript.Semantics.FunctionType(global::System.Array.Empty<(string, global::EraScript.Semantics.EraType, bool)>(), global::EraScript.Semantics.EraType.Void),");
        sb.Append("            ").Append(Quote($"显式结束当前 {model.Kind} 作用域")).AppendLine(",");
        sb.Append("            ").Append(Quote($"【.erc】显式闭合当前 `{model.Kind}(...)` 作用域块。")).AppendLine(",");
        sb.Append("            ").Append(Quote(endVerb + "()")).AppendLine("));");

        string aliasesExpr = model.Aliases.Length == 0
            ? "global::System.Array.Empty<string>()"
            : "new string[] { " + string.Join(", ", model.Aliases.Select(Quote)) + " }";
        string regExpr = model.RegistryName is null ? "null" : Quote(model.RegistryName);
        string topSnippet = BuildTopLevelBlockSnippet(model);

        sb.AppendLine("        return new global::EraScript.Config.EraConfigKindDescriptor(");
        sb.Append("            ").Append(Quote(model.Kind)).AppendLine(",");
        sb.Append("            ").Append(aliasesExpr).AppendLine(",");
        sb.Append("            ").Append(regExpr).AppendLine(",");
        sb.Append("            ").Append(BoolLit(model.IsBuiltIn)).AppendLine(",");
        sb.Append("            ").Append(BoolLit(model.KeyOptional)).AppendLine(",");
        sb.Append("            ").Append(BoolLit(model.AllowExtends)).AppendLine(",");
        sb.Append("            ").Append(Quote(model.Description)).AppendLine(",");
        sb.Append("            ").Append(Quote(topSnippet)).AppendLine(",");
        sb.AppendLine("            fields,");
        sb.AppendLine("            compositeVerbs,");
        sb.AppendLine("            mapVerbs,");
        sb.AppendLine("            verbs).WithFieldDocumentation();");
        sb.AppendLine("    }");
    }

    private static void EmitFieldVerb(StringBuilder sb, string kind, FieldModel field,
        string prefix, string detail, string snippet)
    {
        const string types = "global::EraScript.Semantics.";
        string valueType = field.EraTypeExpr;
        if (field.IsMap)
        {
            valueType = field.IsArray ? EraString
                : $"new {types}MapType({EraString}, fields[{Quote(field.FieldKey)}].MapValueType!)";
        }
        string variadic = field.IsArray ? $", VariadicElementType: {valueType}" : "";
        string name = prefix + field.FieldKey;
        string documentation = $"【.erc {kind}】{detail}";
        sb.AppendLine("        verbs.Add(new global::EraScript.Config.EraConfigVerbDescriptor(");
        sb.AppendLine($"            {Quote(name)},");
        sb.AppendLine($"            new {types}FunctionType(new (string, {types}EraType, bool)[] {{ " +
            $"({Quote(field.FieldKey)}, {valueType}, false) }}, {types}EraType.Void{variadic}),");
        sb.AppendLine($"            {Quote(detail)}, {Quote(documentation)}, {Quote(snippet)}));");

        // 别名复用同一签名，只改调用名，避免替换自定义片段中的其他文本。
        foreach (string alias in field.Aliases)
        {
            string aliasName = prefix + alias;
            string aliasSnippet = snippet.StartsWith(name + "(", StringComparison.Ordinal)
                ? aliasName + snippet.Substring(name.Length) : snippet;
            sb.AppendLine($"        verbs.Add(verbs[verbs.Count - 1] with {{ Name = {Quote(aliasName)}, Snippet = {Quote(aliasSnippet)} }});");
        }
    }
}
