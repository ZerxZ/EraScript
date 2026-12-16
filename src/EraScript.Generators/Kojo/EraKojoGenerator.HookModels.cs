namespace EraScript.Generators;

public sealed partial class EraKojoGenerator
{
    private enum HookPropKind
    {
        None,
        String,
        StringArray,
        Int,
        NullableInt,
        Long,
        NullableLong,
        Double,
        NullableDouble,
        Bool,
        NullableBool,
        Enum,
        ScalarObject,
    }

    private sealed class HookParamModel : IEquatable<HookParamModel>
    {
        public string CsName = "";
        public string CsType = "";
        public string DirectiveKey = "";
        public string CanonicalKey = "";
        public string EraTypeExpr = "global::EraScript.Semantics.EraType.Any";
        public HookPropKind PropKind = HookPropKind.None;
        public int PositionalIndex = -1;
        public bool Optional = true;
        public bool HasSetter;
        public string Detail = "";
        public string Documentation = "";
        public string Snippet = "";

        public bool Equals(HookParamModel? other)
        {
            if (other is null) return false;
            return CsName == other.CsName &&
                   CsType == other.CsType &&
                   DirectiveKey == other.DirectiveKey &&
                   CanonicalKey == other.CanonicalKey &&
                   EraTypeExpr == other.EraTypeExpr &&
                   PropKind == other.PropKind &&
                   PositionalIndex == other.PositionalIndex &&
                   Optional == other.Optional &&
                   HasSetter == other.HasSetter &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   Snippet == other.Snippet;
        }

        public override bool Equals(object? obj) => Equals(obj as HookParamModel);
        public override int GetHashCode() => (CsName.GetHashCode() * 397) ^ DirectiveKey.GetHashCode();
    }

    private sealed class HookTargetModel : IEquatable<HookTargetModel>
    {
        public string Namespace = "";
        public string ClassName = "";
        public string Modifiers = "public partial";
        public string TypeKeyword = "class";
        public bool IsStaticClass;
        public bool HasParameterlessCtor;
        public string DirectiveName = "";
        public string CanonicalName = "";
        public string[] Aliases = Array.Empty<string>();
        public bool IsBuiltIn;
        public string? DefaultContextTypeName;
        public bool IncludeInKojoCompletions = true;
        public bool IncludeInScriptDecorators = true;
        public string Detail = "";
        public string Documentation = "";
        public string SnippetWithoutAt = "";
        public string ScriptDecoratorSnippet = "";
        public HookParamModel[] Parameters = Array.Empty<HookParamModel>();

        public bool Equals(HookTargetModel? other)
        {
            if (other is null) return false;
            return Namespace == other.Namespace &&
                   ClassName == other.ClassName &&
                   Modifiers == other.Modifiers &&
                   TypeKeyword == other.TypeKeyword &&
                   IsStaticClass == other.IsStaticClass &&
                   HasParameterlessCtor == other.HasParameterlessCtor &&
                   DirectiveName == other.DirectiveName &&
                   CanonicalName == other.CanonicalName &&
                   IsBuiltIn == other.IsBuiltIn &&
                   DefaultContextTypeName == other.DefaultContextTypeName &&
                   IncludeInKojoCompletions == other.IncludeInKojoCompletions &&
                   IncludeInScriptDecorators == other.IncludeInScriptDecorators &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   SnippetWithoutAt == other.SnippetWithoutAt &&
                   ScriptDecoratorSnippet == other.ScriptDecoratorSnippet &&
                   Aliases.SequenceEqual(other.Aliases) &&
                   Parameters.SequenceEqual(other.Parameters);
        }

        public override bool Equals(object? obj) => Equals(obj as HookTargetModel);
        public override int GetHashCode() => (Namespace.GetHashCode() * 397) ^ ClassName.GetHashCode();
    }
}
