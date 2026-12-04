using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}

namespace Cronlyn.Generators
{
    /// <summary>A <c>[CronlynJob]</c> class, reduced to values so the incremental pipeline can cache it.</summary>
    internal sealed record JobModel(
        string Name,
        string ClassName,
        string TypeName,
        string? PayloadType,
        string? ResultType,
        bool Registrable,
        bool Serializable,
        EquatableArray<JsonTypeModel> JsonTypes,
        LocationInfo Location);

    /// <summary>The generated JSON metadata of one type: <see cref="Members"/> declares <c>Create_{Id}(JsonSerializerOptions)</c>.</summary>
    internal sealed record JsonTypeModel(string TypeName, string Id, string Members);

    internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan LineSpan)
    {
        public static LocationInfo From(Location location)
            => new(location.SourceTree?.FilePath ?? "", location.SourceSpan, location.GetLineSpan().Span);

        public Location ToLocation() => Location.Create(Path, Span, LineSpan);
    }

    /// <summary>An immutable array compared by its items, for incremental generator models.</summary>
    internal readonly struct EquatableArray<T>(ImmutableArray<T> items) : IEquatable<EquatableArray<T>>, IEnumerable<T>
        where T : IEquatable<T>
    {
        private ImmutableArray<T> Items => items.IsDefault ? ImmutableArray<T>.Empty : items;

        public bool Equals(EquatableArray<T> other) => Items.SequenceEqual(other.Items);

        public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

        public override int GetHashCode() => Items.Aggregate(17, (hash, item) => (hash * 31) + item.GetHashCode());

        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
