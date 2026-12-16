namespace EraScript.Generators;

public sealed partial class EraConfigGenerator
{
    private enum FieldHydrationKind
    {
        None,
        Scalar,
        ScalarObject,
        Enum,
        Collection,
        Array,
        StringConstructibleCollection,
        Map,
        ObjectMap,
    }

    private sealed class MapVerbModel : IEquatable<MapVerbModel>
    {
        public string VerbName = "";
        public string KeyParam = "key";
        public string ValueParam = "value";
        public string ValueEraTypeExpr = "global::EraScript.Semantics.EraType.Any";
        public bool OptionalBoolDefault;
        public bool SymbolicValue;
        public string Description = "";
        public string Snippet = "";

        public bool Equals(MapVerbModel? other)
        {
            if (other is null) return false;
            return VerbName == other.VerbName &&
                   KeyParam == other.KeyParam &&
                   ValueParam == other.ValueParam &&
                   ValueEraTypeExpr == other.ValueEraTypeExpr &&
                   OptionalBoolDefault == other.OptionalBoolDefault &&
                   SymbolicValue == other.SymbolicValue &&
                   Description == other.Description &&
                   Snippet == other.Snippet;
        }

        public override bool Equals(object? obj) => Equals(obj as MapVerbModel);
        public override int GetHashCode() => VerbName.GetHashCode();
    }

    private sealed class CompositeVerbModel : IEquatable<CompositeVerbModel>
    {
        public string VerbName = "";
        public string[] TargetFields = Array.Empty<string>();
        public bool SymbolicArgs;
        public string Description = "";
        public string Snippet = "";

        public bool Equals(CompositeVerbModel? other)
        {
            if (other is null) return false;
            return VerbName == other.VerbName &&
                   SymbolicArgs == other.SymbolicArgs &&
                   Description == other.Description &&
                   Snippet == other.Snippet &&
                   TargetFields.SequenceEqual(other.TargetFields);
        }

        public override bool Equals(object? obj) => Equals(obj as CompositeVerbModel);
        public override int GetHashCode() => VerbName.GetHashCode();
    }

    private sealed class FieldModel : IEquatable<FieldModel>
    {
        public string CsName = "";
        public string FieldKey = "";
        public string CsType = "";
        public string ElemCsType = "";
        public string Reader = "";
        public string Constraints = "";
        public bool? Localized;
        public string EraTypeExpr = "global::EraScript.Semantics.EraType.Any";
        public FieldHydrationKind Hydration = FieldHydrationKind.None;
        public bool HasSetter;
        public bool IsArray;
        public bool IsMap;
        public bool IsSymbolic;
        public bool RecurseSymbolicObject;
        public bool AllowRemoveVerb;
        public string Description = "";
        public string SetSnippet = "";
        public string[] Aliases = Array.Empty<string>();
        public List<MapVerbModel> MapVerbs = new List<MapVerbModel>();

        public bool Equals(FieldModel? other)
        {
            if (other is null) return false;
            return CsName == other.CsName &&
                   FieldKey == other.FieldKey &&
                   CsType == other.CsType &&
                   ElemCsType == other.ElemCsType &&
                   Reader == other.Reader &&
                   Constraints == other.Constraints &&
                   Localized == other.Localized &&
                   EraTypeExpr == other.EraTypeExpr &&
                   Hydration == other.Hydration &&
                   HasSetter == other.HasSetter &&
                   IsArray == other.IsArray &&
                   IsMap == other.IsMap &&
                   IsSymbolic == other.IsSymbolic &&
                   RecurseSymbolicObject == other.RecurseSymbolicObject &&
                   AllowRemoveVerb == other.AllowRemoveVerb &&
                   Description == other.Description &&
                   SetSnippet == other.SetSnippet &&
                   Aliases.SequenceEqual(other.Aliases) &&
                   MapVerbs.SequenceEqual(other.MapVerbs);
        }

        public override bool Equals(object? obj) => Equals(obj as FieldModel);
        public override int GetHashCode() => FieldKey.GetHashCode();
    }

    private sealed class ConfigTargetModel : IEquatable<ConfigTargetModel>
    {
        public string Namespace = "";
        public string TypeName = "";
        public string FullTypeName = "";
        public string SafeHintName = "";
        public string Accessibility = "public";
        public string TypeKeyword = "class";
        public bool HasParameterlessCtor;
        public string Kind = "";
        public string? RegistryName;
        public bool IsBuiltIn;
        public bool KeyOptional;
        public bool AllowExtends = true;
        public string Description = "";
        public string[] Aliases = Array.Empty<string>();
        public string? KeyPropertyCsName;
        public string? ExtendsPropertyCsName;
        public List<FieldModel> Fields = new List<FieldModel>();
        public List<CompositeVerbModel> CompositeVerbs = new List<CompositeVerbModel>();

        public bool Equals(ConfigTargetModel? other)
        {
            if (other is null) return false;
            return Namespace == other.Namespace &&
                   TypeName == other.TypeName &&
                   FullTypeName == other.FullTypeName &&
                   Accessibility == other.Accessibility &&
                   TypeKeyword == other.TypeKeyword &&
                   HasParameterlessCtor == other.HasParameterlessCtor &&
                   Kind == other.Kind &&
                   RegistryName == other.RegistryName &&
                   IsBuiltIn == other.IsBuiltIn &&
                   KeyOptional == other.KeyOptional &&
                   AllowExtends == other.AllowExtends &&
                   Description == other.Description &&
                   KeyPropertyCsName == other.KeyPropertyCsName &&
                   ExtendsPropertyCsName == other.ExtendsPropertyCsName &&
                   Aliases.SequenceEqual(other.Aliases) &&
                   Fields.SequenceEqual(other.Fields) &&
                   CompositeVerbs.SequenceEqual(other.CompositeVerbs);
        }

        public override bool Equals(object? obj) => Equals(obj as ConfigTargetModel);
        public override int GetHashCode() => FullTypeName.GetHashCode();
    }
}
