using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Text.Json;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// An answer a page asked to send, held until the viewer sends or discards it.
public sealed class PageAnswerViewModel : ReactiveObject, IDisposable {
    /// Script picks the moment an answer appears or changes, so a click already on its way must not send it.
    public static readonly TimeSpan ArmDelay = TimeSpan.FromMilliseconds(800);
    /// A page writes the payload and can make it any shape up to the bridge's size cap; the bar has to stay responsive.
    const int MaxFields = 100;
    const int MaxValueLength = 4096;

    readonly ITimer _arm;

    public PageAnswerViewModel(JsonElement payload, TimeProvider time, Action<JsonElement> send, Action discard) {
        Fields = FieldsOf(payload);
        SendCommand = ReactiveCommand.Create(() => send(payload), this.WhenAnyValue(vm => vm.IsArmed));
        DiscardCommand = ReactiveCommand.Create(discard);
        _arm = time.CreateTimer(_ => RxSchedulers.MainThreadScheduler.Schedule(() => IsArmed = true), null, ArmDelay, Timeout.InfiniteTimeSpan);
    }

    public IReadOnlyList<PageAnswerField> Fields { get; }
    public bool IsEmpty => Fields.Count == 0;

    public bool IsArmed { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public ReactiveCommand<Unit, Unit> SendCommand { get; }
    public ReactiveCommand<Unit, Unit> DiscardCommand { get; }

    public void Dispose() => _arm.Dispose();

    static IReadOnlyList<PageAnswerField> FieldsOf(JsonElement payload) {
        if (payload.ValueKind != JsonValueKind.Object) return [new("Answer", ValueOf(payload))];
        var fields = payload.EnumerateObject().Take(MaxFields).Select(p => new PageAnswerField(Cut(NameOf(p)), ValueOf(p.Value))).ToList();
        var hidden = payload.EnumerateObject().Count() - fields.Count;
        if (hidden > 0) fields.Add(new("Not shown", $"{hidden} more fields"));
        return fields;
    }

    static string ValueOf(JsonElement value) => Cut(value.ValueKind switch {
        JsonValueKind.String => TextOf(value),
        JsonValueKind.Array when value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String) =>
            string.Join(", ", value.EnumerateArray().Select(TextOf)),
        JsonValueKind.True  => "Yes",
        JsonValueKind.False => "No",
        JsonValueKind.Null  => "",
        _                   => value.GetRawText(),
    });

    /// A lone surrogate survives JSON.stringify as an escape that has no string form.
    static string TextOf(JsonElement value) {
        try {
            return value.GetString() ?? "";
        } catch (InvalidOperationException) {
            return value.GetRawText();
        }
    }

    static string NameOf(JsonProperty property) {
        try {
            return property.Name;
        } catch (InvalidOperationException) {
            return "(unreadable name)";
        }
    }

    static string Cut(string text) => text.Length <= MaxValueLength ? text : $"{text[..MaxValueLength]}… ({text.Length - MaxValueLength} more characters)";
}
