using System.Globalization;
using Capacitor.Cli.Core.LocalEdition;
using ReactiveUI.Reactive;

namespace Capacitor.App.Services.LocalSetup;

/// The `embeddings_*` lines of one setup run: the Ollama model pull or the built-in model download, and whether the
/// step ended in search by meaning or by keyword. A skip never fails the run. When the run was asked for keyword
/// search, even as an unchosen recommendation that passes no flag, a skip reads as that choice rather than as the
/// Ollama probe setup makes without a flag.
public sealed class LocalEmbeddingProgress(LocalEmbeddingChoice? asked = null) : ReactiveObject {
    long _bytes;
    string? _removed;

    const string BuiltinName = "the built-in model";
    const string CohereName = "Cohere";
    const string KeywordAsChosen = "Search by keyword, as chosen.";

    public InstallRow Row { get; } = new();

    /// The model the step is working on, from its latest line.
    public string? Model {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool Pulling {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public double? PullFraction {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? ConfiguredModel {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// The model `ConfiguredModel` replaced: everything stored is embedded again in the background.
    public string? ReplacedModel {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? SkipCode {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? SkipMessage {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// The step ended with Cohere, through the server's Cohere connection.
    public bool Cohere {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// The step works on, or ended with, the built-in model rather than an Ollama model.
    public bool Builtin {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool Configured => ConfiguredModel is not null;

    public bool Skipped => SkipCode is not null;

    /// How search works once the step ended, then what became of a built-in model it left unused; null while it runs
    /// or when it never reported.
    public string? Summary => _removed is null ? Outcome : Outcome is { } outcome ? $"{outcome} {_removed}" : _removed;

    string? Outcome => ConfiguredModel is { } model
        ? $"Search by meaning with {model}."
        : SkipCode switch {
            null                                 => null,
            "declined"                           => KeywordAsChosen,
            _ when asked is { ByMeaning: false } => KeywordAsChosen,
            "ollama_not_found"                    => "kcap couldn’t reach Ollama. Keyword search is still available. Start Ollama, then choose a model in Search settings.",
            "pull_failed" or "model_download_failed" => "The search model couldn’t be downloaded. Keyword search is still available. Check your connection, then try again in Search settings.",
            "model_unusable"                     => "kcap couldn’t use this search model. Keyword search is still available. Choose another model in Search settings.",
            "builtin_unavailable"                => "The built-in search model is unavailable. Keyword search is still available. Choose another model in Search settings.",
            "write_failed"                       => "kcap couldn’t save the search settings. Keyword search is still available. Check that you can write to the kcap settings folder, then try again.",
            _                                     => "Search settings couldn’t be updated. Keyword search is still available. Open Search settings to try again.",
        };

    public string? ReembedNote => ConfiguredModel switch {
        null                                => null,
        var model when ReplacedModel is { } replaced
            => $"The search index is being rebuilt with {model} in the background after switching from {replaced}. Your saved information is kept.",
        var model                           => $"The search index for saved information is being built with {model} in the background.",
    };

    public string? PullText {
        get {
            if (!Pulling) return null;

            var text = Builtin ? $"Downloading the built-in search model{BuiltinSize}…"
                : Model is { } model ? $"Downloading the Ollama model {model}…"
                : null;

            return text is null || PullFraction is not { } f ? text : $"{text} {(int)Math.Round(f * 100)}%";
        }
    }

    string BuiltinSize => _bytes > 0 ? $" ({(_bytes / (1024.0 * 1024.0)).ToString("0", CultureInfo.InvariantCulture)} MB)" : "";

    /// True when the line was an `embeddings_*` event.
    public bool Apply(LocalSetupLine line) {
        var root = line.Root;
        switch (line.Event) {
            case "embeddings_ollama_found":
                Begin();
                break;
            case "embeddings_model_pulling":
                Begin();
                Model        = root.Str("model") ?? Model;
                _bytes       = 0;
                Pulling      = true;
                PullFraction = null;
                break;
            case "embeddings_model_progress":
                Begin();
                Model = root.Str("model") ?? Model;
                if (root.Num("bytes") is > 0 and var total) _bytes = total;
                Pulling      = true;
                PullFraction = _bytes > 0 ? Math.Clamp((double)(root.Num("received") ?? 0) / _bytes, 0, 1) : null;
                break;
            case "embeddings_model_ready":
                Begin();
                Model   = root.Str("model") ?? Model;
                Pulling = false;
                break;
            case "embeddings_builtin_downloading":
            case "embeddings_builtin_progress":
                Begin();
                Builtin = true;
                if (root.Num("bytes") is > 0 and var size) _bytes = size;
                Pulling      = true;
                PullFraction = _bytes > 0 && line.Event == "embeddings_builtin_progress"
                    ? Math.Clamp((double)(root.Num("received") ?? 0) / _bytes, 0, 1)
                    : null;
                break;
            case "embeddings_configured" when root.Str("provider") == "builtin":
                Builtin         = true;
                Model           = BuiltinName;
                ReplacedModel   = root.Str("replaced_model");
                ConfiguredModel = BuiltinName;
                SkipCode        = null;
                SkipMessage     = null;
                End(RowState.Done);
                break;
            case "embeddings_configured" when root.Str("provider") == "cohere":
                Builtin         = false;
                Cohere          = true;
                Model           = CohereName;
                ReplacedModel   = root.Str("replaced_model");
                ConfiguredModel = CohereName;
                SkipCode        = null;
                SkipMessage     = null;
                End(RowState.Done);
                break;
            case "embeddings_configured":
                Builtin         = false;
                Model           = root.Str("model") ?? Model;
                ReplacedModel   = root.Str("replaced_model");
                ConfiguredModel = Model;
                SkipCode        = null;
                SkipMessage     = null;
                End(RowState.Done);
                break;
            // The unit serves a configured model before setup records it, so a failed record leaves it serving.
            case "embeddings_skipped" when Configured:
                break;
            case "embeddings_skipped":
                SkipMessage = root.Str("message");
                Console.Error.WriteLine($"kcap: search model setup skipped: {SkipMessage}");
                SkipCode    = root.Str("code") ?? "unknown";
                End(RowState.Skipped);
                break;
            case "embeddings_builtin_removed":
                var freed = root.Num("bytes");
                var left = root.Num("bytes_left");
                var location = root.Str("path") is { Length: > 0 } directory ? $" in {directory}" : "";
                _removed = (freed, left) switch {
                    (> 0, 0) => $"Removed the built-in search model{location}, freeing {LocalModelSets.Megabytes(freed.Value)} MB.",
                    (> 0, > 0) => $"Freed {LocalModelSets.Megabytes(freed.Value)} MB. {LocalModelSets.Megabytes(left.Value)} MB of unused search model files remain{location}. Close any apps using those files before removing them.",
                    (> 0, _) => $"Freed {LocalModelSets.Megabytes(freed.Value)} MB while removing unused search model files{location}.",
                    _ => $"kcap couldn’t remove the unused built-in search model{location}. Close any apps using those files before removing them.",
                };
                break;
            default:
                return false;
        }
        Restate();
        return true;
    }

    /// The run moved past the step without its end line.
    public void Close() {
        if (Row.State != RowState.Running) return;

        End(RowState.Done);
        Restate();
    }

    /// A run that settled without success leaves nothing in flight.
    public void Halt() {
        Pulling = false;
        if (Row.State == RowState.Running) Row.State = RowState.Pending;
        Restate();
    }

    void Begin() {
        if (Row.State == RowState.Pending) Row.State = RowState.Running;
    }

    void End(RowState state) {
        Pulling   = false;
        Row.State = state;
    }

    void Restate() {
        this.RaisePropertyChanged(nameof(Configured));
        this.RaisePropertyChanged(nameof(Skipped));
        this.RaisePropertyChanged(nameof(Summary));
        this.RaisePropertyChanged(nameof(ReembedNote));
        this.RaisePropertyChanged(nameof(PullText));
    }
}
