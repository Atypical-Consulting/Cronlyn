using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cronlyn.Generators;

/// <summary>
/// Builds System.Text.Json metadata (<c>JsonMetadataServices</c>) for a payload type and every type it reaches, so payloads
/// serialize under NativeAOT without reflection. The System.Text.Json generator cannot be used: generators do not see each
/// other's output. Returns null for a type that is not JSON-serializable (CRN030).
/// </summary>
/// <remarks>ponytail: covers the shapes payloads use (records, classes, structs, enums, primitives, common collections), honours
/// [JsonPropertyName], [JsonIgnore] and [JsonConstructor]; no custom converters or polymorphism. Extend here when a payload needs more.</remarks>
internal static class PayloadJson
{
    private const string Metadata = "global::System.Text.Json.Serialization.Metadata.";
    private const string Services = Metadata + "JsonMetadataServices.";

    public static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat;

    private static readonly Dictionary<string, string> Converters = new(System.StringComparer.Ordinal)
    {
        ["System.Boolean"] = "BooleanConverter",
        ["System.Byte"] = "ByteConverter",
        ["System.Byte[]"] = "ByteArrayConverter",
        ["System.Char"] = "CharConverter",
        ["System.DateTime"] = "DateTimeConverter",
        ["System.DateTimeOffset"] = "DateTimeOffsetConverter",
        ["System.DateOnly"] = "DateOnlyConverter",
        ["System.TimeOnly"] = "TimeOnlyConverter",
        ["System.Decimal"] = "DecimalConverter",
        ["System.Double"] = "DoubleConverter",
        ["System.Guid"] = "GuidConverter",
        ["System.Half"] = "HalfConverter",
        ["System.Int16"] = "Int16Converter",
        ["System.Int32"] = "Int32Converter",
        ["System.Int64"] = "Int64Converter",
        ["System.Int128"] = "Int128Converter",
        ["System.SByte"] = "SByteConverter",
        ["System.Single"] = "SingleConverter",
        ["System.String"] = "StringConverter",
        ["System.TimeSpan"] = "TimeSpanConverter",
        ["System.UInt16"] = "UInt16Converter",
        ["System.UInt32"] = "UInt32Converter",
        ["System.UInt64"] = "UInt64Converter",
        ["System.UInt128"] = "UInt128Converter",
        ["System.Uri"] = "UriConverter",
        ["System.Version"] = "VersionConverter",
        ["System.Object"] = "ObjectConverter",
        ["System.Text.Json.JsonElement"] = "JsonElementConverter",
        ["System.Text.Json.JsonDocument"] = "JsonDocumentConverter",
        ["System.Text.Json.Nodes.JsonNode"] = "JsonNodeConverter",
        ["System.Text.Json.Nodes.JsonObject"] = "JsonObjectConverter",
        ["System.Text.Json.Nodes.JsonArray"] = "JsonArrayConverter",
        ["System.Text.Json.Nodes.JsonValue"] = "JsonValueConverter",
    };

    // Collection shape -> (JsonMetadataServices factory, creates the collection itself)
    private static readonly Dictionary<string, (string Factory, bool HasCreator)> Collections = new(System.StringComparer.Ordinal)
    {
        ["System.Collections.Generic.List`1"] = ("CreateListInfo", true),
        ["System.Collections.Generic.IEnumerable`1"] = ("CreateIEnumerableInfo", false),
        ["System.Collections.Generic.IReadOnlyList`1"] = ("CreateIEnumerableInfo", false),
        ["System.Collections.Generic.IReadOnlyCollection`1"] = ("CreateIEnumerableInfo", false),
        ["System.Collections.Generic.IList`1"] = ("CreateIListInfo", false),
        ["System.Collections.Generic.ICollection`1"] = ("CreateICollectionInfo", false),
        ["System.Collections.Generic.HashSet`1"] = ("CreateISetInfo", true),
        ["System.Collections.Generic.Dictionary`2"] = ("CreateDictionaryInfo", true),
        ["System.Collections.Generic.IDictionary`2"] = ("CreateIDictionaryInfo", false),
        ["System.Collections.Generic.IReadOnlyDictionary`2"] = ("CreateIReadOnlyDictionaryInfo", false),
    };

    /// <summary>The metadata for <paramref name="root"/> and the types it reaches, or null if one of them is not serializable.</summary>
    public static ImmutableArray<JsonTypeModel>? Build(ITypeSymbol root, Compilation compilation)
    {
        var models = new List<JsonTypeModel>();
        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        var pending = new Queue<ITypeSymbol>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            var type = pending.Dequeue().WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            var name = type.ToDisplayString(TypeFormat);
            if (!seen.Add(name))
            {
                continue;
            }

            var id = Identifier(name);
            var expression = Describe(type, id, compilation, pending, out var members);
            if (expression is null)
            {
                return null;
            }

            models.Add(new JsonTypeModel(name, id,
                $"    private static {Metadata}JsonTypeInfo Create_{id}(global::System.Text.Json.JsonSerializerOptions options) => {expression};\n{members}"));
        }

        return models.ToImmutableArray();
    }

    private static string? Describe(ITypeSymbol type, string id, Compilation compilation, Queue<ITypeSymbol> pending, out string members)
    {
        members = "";
        var name = type.ToDisplayString(TypeFormat);

        if (Converters.TryGetValue(FullName(type), out var converter))
        {
            return $"{Services}CreateValueInfo<{name}>(options, {Services}{converter})";
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            var underlying = nullable.TypeArguments[0];
            pending.Enqueue(underlying);
            return $"{Services}CreateValueInfo<{name}>(options, {Services}GetNullableConverter<{underlying.ToDisplayString(TypeFormat)}>(options))";
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            return $"{Services}CreateValueInfo<{name}>(options, {Services}GetEnumConverter<{name}>(options))";
        }

        if (type is IArrayTypeSymbol { Rank: 1 } array)
        {
            pending.Enqueue(array.ElementType);
            return $"{Services}CreateArrayInfo<{array.ElementType.ToDisplayString(TypeFormat)}>(options, new {Metadata}JsonCollectionInfoValues<{name}>())";
        }

        if (type is not INamedTypeSymbol named || !compilation.IsSymbolAccessibleWithin(type, compilation.Assembly))
        {
            return null;
        }

        if (named.IsGenericType && Collections.TryGetValue(FullName(named.OriginalDefinition), out var collection))
        {
            foreach (var argument in named.TypeArguments)
            {
                pending.Enqueue(argument);
            }

            var arguments = string.Join(", ", named.TypeArguments.Select(a => a.ToDisplayString(TypeFormat)));
            var creator = collection.HasCreator ? $"ObjectCreator = () => new {name}()" : "";
            return $"{Services}{collection.Factory}<{name}, {arguments}>(options, new {Metadata}JsonCollectionInfoValues<{name}> {{ {creator} }})";
        }

        return DescribeObject(named, id, pending, ref members);
    }

    private static string? DescribeObject(INamedTypeSymbol type, string id, Queue<ITypeSymbol> pending, ref string members)
    {
        // A type of the framework that is not listed above (Stream, Task, Type, delegates, ...) has no JSON contract.
        var ns = type.ContainingNamespace?.ToDisplayString() ?? "";
        if (type.IsAbstract || type.IsStatic || type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsRefLikeType
            || ns == "System" || ns.StartsWith("System.", System.StringComparison.Ordinal) || ns.StartsWith("Microsoft.", System.StringComparison.Ordinal))
        {
            return null;
        }

        var constructors = type.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public
                && !(c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, type)))
            .ToList();
        var constructor = constructors.FirstOrDefault(c => c.GetAttributes().Any(a => FullName(a.AttributeClass) == "System.Text.Json.Serialization.JsonConstructorAttribute"))
            ?? constructors.FirstOrDefault(c => c.Parameters.Length == 0)
            ?? (constructors.Count == 1 ? constructors[0] : null);
        if (constructor is null)
        {
            return null;
        }

        var name = type.ToDisplayString(TypeFormat);
        var code = new StringBuilder();
        var properties = new List<string>();
        var accessors = new StringBuilder();
        foreach (var property in PublicProperties(type))
        {
            var ignore = property.GetAttributes().FirstOrDefault(a => FullName(a.AttributeClass) == "System.Text.Json.Serialization.JsonIgnoreAttribute");
            var condition = ignore?.NamedArguments.FirstOrDefault(a => a.Key == "Condition").Value.Value as int?;
            if (ignore is not null && (condition ?? 1) == 1)
            {
                continue; // JsonIgnoreCondition.Always
            }

            pending.Enqueue(property.Type);
            var propertyType = property.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(TypeFormat);
            var jsonNameArgument = property.GetAttributes()
                .FirstOrDefault(a => FullName(a.AttributeClass) == "System.Text.Json.Serialization.JsonPropertyNameAttribute")
                ?.ConstructorArguments.FirstOrDefault().Value;

            string setter;
            if (property.SetMethod is not { DeclaredAccessibility: Accessibility.Public } set)
            {
                setter = "null";
            }
            else if (!set.IsInitOnly)
            {
                setter = type.IsValueType
                    ? $"static (obj, value) => global::System.Runtime.CompilerServices.Unsafe.Unbox<{name}>(obj).{property.Name} = value"
                    : $"static (obj, value) => (({name})obj).{property.Name} = value";
            }
            else
            {
                // init-only: through an UnsafeAccessor, as the System.Text.Json generator does.
                var accessor = $"__set_{id}_{property.Name}";
                var target = type.IsValueType ? $"ref {name}" : name;
                accessors.Append($"    [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = \"set_{property.Name}\")]\n");
                accessors.Append($"    private static extern void {accessor}({target} obj, {propertyType} value);\n");
                setter = type.IsValueType
                    ? $"static (obj, value) => {accessor}(ref global::System.Runtime.CompilerServices.Unsafe.Unbox<{name}>(obj), value)"
                    : $"static (obj, value) => {accessor}(({name})obj, value)";
            }

            properties.Add(
                $"{Services}CreatePropertyInfo<{propertyType}>(options, new {Metadata}JsonPropertyInfoValues<{propertyType}> {{ " +
                $"IsProperty = true, IsPublic = true, DeclaringType = typeof({property.ContainingType.ToDisplayString(TypeFormat)}), " +
                $"Getter = static obj => (({name})obj).{property.Name}, Setter = {setter}, " +
                (condition is { } c && c != 1 ? $"IgnoreCondition = (global::System.Text.Json.Serialization.JsonIgnoreCondition){c}, " : "") +
                $"PropertyName = \"{property.Name}\", JsonPropertyName = {(jsonNameArgument is string jsonName ? Literal(jsonName) : "null")} }})");
        }

        code.Append($"{Services}CreateObjectInfo<{name}>(options, new {Metadata}JsonObjectInfoValues<{name}> {{ ");
        if (constructor.Parameters.Length == 0)
        {
            code.Append($"ObjectCreator = static () => new {name}(), ");
        }
        else
        {
            foreach (var parameter in constructor.Parameters)
            {
                pending.Enqueue(parameter.Type);
            }

            var args = string.Join(", ", constructor.Parameters.Select((p, i) => $"({p.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(TypeFormat)})args[{i}]"));
            code.Append($"ObjectWithParameterizedConstructorCreator = static args => new {name}({args}), ");
            code.Append($"ConstructorParameterMetadataInitializer = CtorParams_{id}, ");
            var parameters = string.Join(",\n", constructor.Parameters.Select(p =>
                $"        new() {{ Name = {Literal(p.Name)}, ParameterType = typeof({p.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(TypeFormat)}), Position = {p.Ordinal}, " +
                $"HasDefaultValue = {(p.HasExplicitDefaultValue ? "true" : "false")}, DefaultValue = {(p.HasExplicitDefaultValue ? DefaultValue(p) : "null")} }}"));
            members += $"    private static {Metadata}JsonParameterInfoValues[] CtorParams_{id}() => new {Metadata}JsonParameterInfoValues[]\n    {{\n{parameters}\n    }};\n";
        }

        code.Append($"PropertyMetadataInitializer = _ => Properties_{id}(options) }})");
        members += $"    private static {Metadata}JsonPropertyInfo[] Properties_{id}(global::System.Text.Json.JsonSerializerOptions options) => new {Metadata}JsonPropertyInfo[]\n    {{\n"
            + string.Join(",\n", properties.Select(p => "        " + p)) + "\n    };\n" + accessors;
        return code.ToString();
    }

    private static IEnumerable<IPropertySymbol> PublicProperties(INamedTypeSymbol type)
    {
        var names = new HashSet<string>(System.StringComparer.Ordinal);
        for (var current = type; current is { SpecialType: not SpecialType.System_Object and not SpecialType.System_ValueType }; current = current.BaseType)
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (property is { IsStatic: false, IsIndexer: false, DeclaredAccessibility: Accessibility.Public, GetMethod.DeclaredAccessibility: Accessibility.Public }
                    && property.Name != "EqualityContract" && names.Add(property.Name))
                {
                    yield return property;
                }
            }
        }
    }

    private static string DefaultValue(IParameterSymbol parameter) => parameter.ExplicitDefaultValue switch
    {
        null => "null",
        _ when parameter.Type.TypeKind == TypeKind.Enum => $"({parameter.Type.ToDisplayString(TypeFormat)}){System.Convert.ToInt64(parameter.ExplicitDefaultValue, CultureInfo.InvariantCulture)}",
        string s => Literal(s),
        bool b => b ? "true" : "false",
        char ch => SymbolDisplay.FormatLiteral(ch, quote: true),
        var value => $"({parameter.Type.ToDisplayString(TypeFormat)})({System.Convert.ToString(value, CultureInfo.InvariantCulture)})",
    };

    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

    public static string FullName(ITypeSymbol? type) => type switch
    {
        null => "",
        IArrayTypeSymbol array => FullName(array.ElementType) + "[]",
        _ when type.ContainingNamespace is { IsGlobalNamespace: false } ns => $"{ns.ToDisplayString()}.{type.MetadataName}",
        _ => type.MetadataName,
    };

    private static string Identifier(string typeName)
    {
        var builder = new StringBuilder();
        foreach (var ch in typeName.Replace("global::", ""))
        {
            builder.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        }

        // FNV-1a: string.GetHashCode is randomized per process, and generated code must be deterministic.
        var hash = 2166136261;
        foreach (var ch in typeName)
        {
            hash = unchecked((hash ^ ch) * 16777619);
        }

        return builder.Append('_').Append(hash.ToString("x8", CultureInfo.InvariantCulture)).ToString();
    }
}
