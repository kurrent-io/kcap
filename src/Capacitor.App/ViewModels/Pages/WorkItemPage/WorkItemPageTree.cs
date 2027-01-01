using System.Collections.ObjectModel;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

public sealed record WorkItemPageTree(ReadOnlyCollection<WorkItemPageTreeRow> Rows, bool HasBlockers) {
    public static WorkItemPageTree Empty { get; } = new(ReadOnlyCollection<WorkItemPageTreeRow>.Empty, false);

    public static WorkItemPageTree Create(IReadOnlyList<WorkItemPagePart> parts) => new Builder(parts).Build();

    sealed class Builder {
        readonly IReadOnlyList<WorkItemPagePart> _parts;
        readonly Dictionary<string, WorkItemPagePart> _partsById;
        readonly Dictionary<string, int> _chainLengthsByPartId = new(StringComparer.Ordinal);
        readonly Dictionary<string, string?> _parentIdsByPartId;
        readonly ILookup<string, WorkItemPagePart> _childrenByParentId;
        readonly HashSet<string> _visitedPartIds = new(StringComparer.Ordinal);
        readonly List<WorkItemPageTreeRow> _rows = [];

        public Builder(IReadOnlyList<WorkItemPagePart> parts) {
            _parts = parts;
            _partsById = parts.ToDictionary(part => part.Id, StringComparer.Ordinal);
            _parentIdsByPartId = parts.ToDictionary(part => part.Id, FindParentId, StringComparer.Ordinal);
            _childrenByParentId = parts
                .Where(part => _parentIdsByPartId[part.Id] is not null)
                .ToLookup(part => _parentIdsByPartId[part.Id]!, StringComparer.Ordinal);
        }

        public WorkItemPageTree Build() {
            foreach (var root in _parts.Where(part => _parentIdsByPartId[part.Id] is null)) AddSubtree(root, ReadOnlyCollection<bool>.Empty);
            foreach (var part in _parts.Where(part => !_visitedPartIds.Contains(part.Id))) AddSubtree(part, ReadOnlyCollection<bool>.Empty);
            return new(_rows.AsReadOnly(), _parts.Any(part => ListKnownBlockerIds(part).Any()));
        }

        void AddSubtree(WorkItemPagePart part, ReadOnlyCollection<bool> connectorContinues) {
            _visitedPartIds.Add(part.Id);
            var children = _childrenByParentId[part.Id].Where(child => !_visitedPartIds.Contains(child.Id)).ToList();
            var additionalBlockerTitles = ListKnownBlockerIds(part)
                .Where(blockerId => blockerId != _parentIdsByPartId[part.Id])
                .Select(blockerId => _partsById[blockerId].Title)
                .ToList()
                .AsReadOnly();

            _rows.Add(new(part, connectorContinues,
                HasChildren: children.Count > 0,
                IsSubsequentRoot: connectorContinues.Count == 0 && _rows.Count > 0,
                AdditionalBlockerTitles: additionalBlockerTitles));

            for (var i = 0; i < children.Count; i++)
                if (!_visitedPartIds.Contains(children[i].Id)) AddSubtree(children[i], new([.. connectorContinues, i < children.Count - 1]));
        }

        string? FindParentId(WorkItemPagePart part) => ListKnownBlockerIds(part).MaxBy(GetBlockerChainLength);

        int GetBlockerChainLength(string partId) {
            if (_chainLengthsByPartId.TryGetValue(partId, out var known)) return known;

            _chainLengthsByPartId[partId] = 0;
            var blockerIds = ListKnownBlockerIds(_partsById[partId]).ToList();
            var length = blockerIds.Count == 0 ? 0 : 1 + blockerIds.Max(GetBlockerChainLength);
            return _chainLengthsByPartId[partId] = length;
        }

        IEnumerable<string> ListKnownBlockerIds(WorkItemPagePart part) => part.BlockerIds.Where(_partsById.ContainsKey);
    }
}
