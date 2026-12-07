namespace Capacitor.App.ViewModels;

/// Turn starts also bound the preceding interval. Folded starts share the displayed header's position.
internal sealed class ChatTurnIndex {
    readonly List<ChatTurnDestination> _starts = [];
    int _number;
    bool _hasPrompt;
    bool _inOutput;

    public IReadOnlyList<ChatTurnDestination> Starts => _starts;
    public int IndexedRows { get; private set; }
    public int Prompts => _number;
    /// Whether the last row indexed was a folded topic, whose rows return right after it when it expands.
    public bool EndsInFold { get; private set; }

    public void Reset() {
        _starts.Clear();
        IndexedRows = 0;
        EndsInFold = false;
        _number = 0;
        _hasPrompt = false;
        _inOutput = false;
    }

    public void Append(IReadOnlyList<ChatItemViewModel> rows, bool hasOlder) {
        for (; IndexedRows < rows.Count; IndexedRows++) {
            var row = rows[IndexedRows];
            EndsInFold = row is ChatTopicItem { IsExpanded: false };
            if (row is ChatTopicItem { IsExpanded: false } fold) {
                foreach (var hidden in fold.Hidden) Add(hidden, folded: true, hasOlder);
            } else Add(row, folded: false, hasOlder);
        }
    }

    void Add(ChatItemViewModel row, bool folded, bool hasOlder) {
        switch (row) {
            case ChatTopicItem or ChatTopicEndItem or PendingCardItem:
                return;
            case UserTurnItem { IsUndelivered: false }:
                _starts.Add(new(row, IndexedRows, ++_number, folded, Partial: false));
                _hasPrompt = _inOutput = true;
                break;
            case ShellCommandItem { HasCommand: true } or UserTurnItem:
                _starts.Add(new(row, IndexedRows, 0, folded, Partial: false));
                _inOutput = false;
                break;
            case SystemNoteItem when !_inOutput:
                _starts.Add(new(row, IndexedRows, 0, folded, Partial: false));
                break;
            default:
                if (!_inOutput) _starts.Add(new(row, IndexedRows, 0, folded, Partial: !_hasPrompt && hasOlder));
                _inOutput = true;
                break;
        }
    }

    /// The start whose interval holds the row, or -1 before the first start.
    public int StartAt(int row) {
        var index = LowerBound(row);
        if (index == _starts.Count || _starts[index].ProjectedIndex > row) index--;
        return index;
    }

    public int LowerBound(int row) {
        var left = 0;
        var right = _starts.Count;
        while (left < right) {
            var middle = left + (right - left) / 2;
            if (_starts[middle].ProjectedIndex < row) left = middle + 1;
            else right = middle;
        }
        return left;
    }
}
