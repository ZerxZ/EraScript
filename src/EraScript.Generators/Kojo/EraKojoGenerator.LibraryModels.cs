using static EraScript.Generators.MethodAnalyzer;

namespace EraScript.Generators;

public sealed partial class EraKojoGenerator
{
    private sealed class CommandModel : IEquatable<CommandModel>
    {
        public string CsName = "";
        public string FunctionName = "";
        public string? DirectiveName;
        public string[] Aliases = Array.Empty<string>();
        public bool ExposeDirective = true;
        public bool RegisterGlobal = true;
        public bool IsLocalized;
        public int StageEffectInt;
        public int ArgumentStyle;
        public bool AllowInline;
        public MethodModel Binding = new();
        public string Detail = "";
        public string Documentation = "";
        public string SnippetWithoutAt = "";

        public bool Equals(CommandModel? other)
        {
            if (other is null) return false;
            return CsName == other.CsName &&
                   FunctionName == other.FunctionName &&
                   DirectiveName == other.DirectiveName &&
                   ExposeDirective == other.ExposeDirective &&
                   RegisterGlobal == other.RegisterGlobal &&
                   IsLocalized == other.IsLocalized &&
                   StageEffectInt == other.StageEffectInt &&
                   ArgumentStyle == other.ArgumentStyle &&
                   AllowInline == other.AllowInline &&
                   Binding == other.Binding &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   SnippetWithoutAt == other.SnippetWithoutAt &&
                   Aliases.SequenceEqual(other.Aliases);
        }

        public override bool Equals(object? obj) => Equals(obj as CommandModel);
        public override int GetHashCode() => FunctionName.GetHashCode();
    }

    private sealed class ControlDirectiveModel : IEquatable<ControlDirectiveModel>
    {
        public string Name = "";
        public int KindInt;
        public string[] Aliases = Array.Empty<string>();
        public bool IsTopLevel;
        public bool HasScriptTail;
        public string Detail = "";
        public string Documentation = "";
        public string SnippetWithoutAt = "";

        public bool Equals(ControlDirectiveModel? other)
        {
            if (other is null) return false;
            return Name == other.Name &&
                   KindInt == other.KindInt &&
                   IsTopLevel == other.IsTopLevel &&
                   HasScriptTail == other.HasScriptTail &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   SnippetWithoutAt == other.SnippetWithoutAt &&
                   Aliases.SequenceEqual(other.Aliases);
        }

        public override bool Equals(object? obj) => Equals(obj as ControlDirectiveModel);
        public override int GetHashCode() => Name.GetHashCode();
    }

    private sealed class MetaKeyModel : IEquatable<MetaKeyModel>
    {
        public string Name = "";
        public string CanonicalKey = "";
        public int TargetsInt = 1;
        public int DialogueValue;
        public bool ValueIsExpression = true;
        public bool InterpolateStringValue;
        public bool IncludeInChoiceCompletions = true;
        public string Detail = "";
        public string Documentation = "";
        public string Snippet = "";

        public bool Equals(MetaKeyModel? other)
        {
            if (other is null) return false;
            return Name == other.Name &&
                   CanonicalKey == other.CanonicalKey &&
                   TargetsInt == other.TargetsInt &&
                   DialogueValue == other.DialogueValue &&
                   ValueIsExpression == other.ValueIsExpression &&
                   InterpolateStringValue == other.InterpolateStringValue &&
                   IncludeInChoiceCompletions == other.IncludeInChoiceCompletions &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation &&
                   Snippet == other.Snippet;
        }

        public override bool Equals(object? obj) => Equals(obj as MetaKeyModel);
        public override int GetHashCode() => Name.GetHashCode();
    }

    private sealed class PacingTagModel : IEquatable<PacingTagModel>
    {
        public string Label = "";
        public string RegexPattern = "";
        public int Effect;
        public string InsertText = "";
        public bool IsSnippet;
        public bool IncludeInCompletions = true;
        public string Detail = "";
        public string Documentation = "";

        public bool Equals(PacingTagModel? other)
        {
            if (other is null) return false;
            return Label == other.Label &&
                   RegexPattern == other.RegexPattern &&
                   Effect == other.Effect &&
                   InsertText == other.InsertText &&
                   IsSnippet == other.IsSnippet &&
                   IncludeInCompletions == other.IncludeInCompletions &&
                   Detail == other.Detail &&
                   Documentation == other.Documentation;
        }

        public override bool Equals(object? obj) => Equals(obj as PacingTagModel);
        public override int GetHashCode() => Label.GetHashCode();
    }

    private sealed class LibraryTargetModel : IEquatable<LibraryTargetModel>
    {
        public string Namespace = "";
        public string ClassName = "";
        public string Modifiers = "public partial";
        public string TypeKeyword = "class";
        public bool IsStaticClass;
        public bool IsBuiltIn;
        public bool SchemaOnly;
        public bool HasOtherBindingAttribute;
        public bool HasLuaCSharp;
        public bool HasBackendAbstractions;
        public ControlDirectiveModel[] ControlDirectives = Array.Empty<ControlDirectiveModel>();
        public CommandModel[] Commands = Array.Empty<CommandModel>();
        public MetaKeyModel[] MetaKeys = Array.Empty<MetaKeyModel>();
        public PacingTagModel[] PacingTags = Array.Empty<PacingTagModel>();

        public bool Equals(LibraryTargetModel? other)
        {
            if (other is null) return false;
            return Namespace == other.Namespace &&
                   ClassName == other.ClassName &&
                   Modifiers == other.Modifiers &&
                   TypeKeyword == other.TypeKeyword &&
                   IsStaticClass == other.IsStaticClass &&
                   IsBuiltIn == other.IsBuiltIn &&
                   SchemaOnly == other.SchemaOnly &&
                   HasOtherBindingAttribute == other.HasOtherBindingAttribute &&
                   HasLuaCSharp == other.HasLuaCSharp &&
                   HasBackendAbstractions == other.HasBackendAbstractions &&
                   ControlDirectives.SequenceEqual(other.ControlDirectives) &&
                   Commands.SequenceEqual(other.Commands) &&
                   MetaKeys.SequenceEqual(other.MetaKeys) &&
                   PacingTags.SequenceEqual(other.PacingTags);
        }

        public override bool Equals(object? obj) => Equals(obj as LibraryTargetModel);
        public override int GetHashCode() => (Namespace.GetHashCode() * 397) ^ ClassName.GetHashCode();
    }
}
