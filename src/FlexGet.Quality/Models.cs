using System.Collections.ObjectModel;

namespace FlexGet.Quality
{
    public enum ComponentKind { Resolution, Source, Codec, ColorRange, Audio }
    public enum QualityStatus { Success, InvalidInput, UnsupportedSyntax, UnsupportedUnicode, InputLimit, ComplexityLimit, OperationLimit, Cancelled, InvalidLimits }
    public sealed record QualityLimits(int MaxInputLength = 16384, int MaxTokens = 256, int MaxOperations = 2000000);
    public sealed record QualityResult<T>(QualityStatus Status, T? Value) where T : class
    {
        public override string ToString() => Status.ToString();
    }

    /// <summary>Identity is category and rank, matching upstream (including duplicate codec aliases).</summary>
    public sealed class QualityComponent : IEquatable<QualityComponent>
    {
        internal QualityComponent(int kind, int rank, string name, int? modifier)
            => (Kind, Rank, Name, Modifier) = ((ComponentKind)kind, rank, name, modifier);
        public ComponentKind Kind { get; }
        public int Rank { get; }
        public string Name { get; }
        public int? Modifier { get; }
        public bool Equals(QualityComponent? other) => other is not null && Kind == other.Kind && Rank == other.Rank;
        public override bool Equals(object? obj) => obj is QualityComponent other && Equals(other);
        public override int GetHashCode() => ((int)Kind * 397) ^ Rank;
        public override string ToString() => Name;
        public int? CompareWithinKind(QualityComponent? other) => other is not null && Kind == other.Kind ? Rank.CompareTo(other.Rank) : null;
    }

    public sealed class QualityValue : IEquatable<QualityValue>, IComparable<QualityValue>
    {
        internal QualityValue(QualityComponent[] components, string remaining)
        {
            Components = Array.AsReadOnly((QualityComponent[])components.Clone());
            RemainingText = remaining;
            Name = string.Join(' ', components.Where(c => c.Rank != 0).Select(c => c.Name));
            if (Name.Length == 0) Name = "unknown";
        }
        public ReadOnlyCollection<QualityComponent> Components { get; }
        public string Name { get; }
        /// <summary>Caller data, never a diagnostic. Do not log or display without a separate privacy policy.</summary>
        public string RemainingText { get; }
        public bool IsKnown => Components.Any(c => c.Rank != 0);
        public int Modifier => Components.Sum(c => c.Modifier ?? 0);
        public int CompareTo(QualityValue? other)
        {
            if (other is null) return 1;
            int comparison = Modifier.CompareTo(other.Modifier);
            for (int i = 0; comparison == 0 && i < 5; i++) comparison = Components[i].Rank.CompareTo(other.Components[i].Rank);
            return comparison;
        }
        public bool Contains(QualityValue? other) => other is not null && IsKnown && other.IsKnown &&
            Components.Zip(other.Components).All(pair => pair.Second.Rank == 0 || pair.First.Equals(pair.Second));
        public bool Equals(QualityValue? other) => other is not null && CompareTo(other) == 0;
        public override bool Equals(object? obj) => obj is QualityValue other && Equals(other);
        public override int GetHashCode()
        {
            int hash = Modifier;
            foreach (var c in Components) hash = unchecked(hash * 397 ^ c.Rank);
            return hash;
        }
        public override string ToString() => Name;
    }

    public sealed class RequirementComponent
    {
        internal RequirementComponent(int kind, QualityComponent? min, QualityComponent? max,
            IEnumerable<QualityComponent> acceptable, IEnumerable<QualityComponent> excluded)
        {
            Kind = (ComponentKind)kind; Minimum = min; Maximum = max;
            Acceptable = Array.AsReadOnly(acceptable.Distinct().OrderBy(c => c.Name, StringComparer.Ordinal).ToArray());
            Excluded = Array.AsReadOnly(excluded.Distinct().OrderBy(c => c.Name, StringComparer.Ordinal).ToArray());
        }
        public ComponentKind Kind { get; }
        public QualityComponent? Minimum { get; }
        public QualityComponent? Maximum { get; }
        public ReadOnlyCollection<QualityComponent> Acceptable { get; }
        public ReadOnlyCollection<QualityComponent> Excluded { get; }
        internal bool Allows(QualityComponent component, bool loose) => !Excluded.Contains(component) &&
            (loose || Acceptable.Contains(component) ||
            (Minimum is not null || Maximum is not null
                ? (Minimum is null || component.Rank >= Minimum.Rank) && (Maximum is null || component.Rank <= Maximum.Rank)
                : Acceptable.Count == 0));
        public override string ToString() => Kind.ToString();
    }

    /// <summary>No value equality/hash contract: upstream minimum-bound equality is inconsistent with hashing.</summary>
    public sealed class QualityRequirements
    {
        internal QualityRequirements(RequirementComponent[] components, string expression)
            => (Components, Expression) = (Array.AsReadOnly((RequirementComponent[])components.Clone()), expression);
        public ReadOnlyCollection<RequirementComponent> Components { get; }
        /// <summary>Lowercase caller expression as data, not a diagnostic.</summary>
        public string Expression { get; }
        public bool Allows(QualityValue? quality, bool loose = false) => quality is not null &&
            Components.Zip(quality.Components).All(pair => pair.First.Allows(pair.Second, loose));
        // Unlike upstream __repr__, do not implicitly render a caller-supplied expression.
        public override string ToString() => "QualityRequirements";
    }
}
