using System.Globalization;
using Avalonia.Data.Converters;
using Capacitor.App.Services;

namespace Capacitor.App.Views;

/// AgentChip's label: "Claude · Fable 5" — vendor label plus the model's label in the effective model
/// catalog (4th binding), by <see cref="HostedHarnessCatalog.ModelLabelFor"/>. Same "left · right" shape
/// as Effort/Permissions. The chosen account (5th binding) follows as "· work", and is null while the
/// default is chosen.
public sealed class AgentChipTextConverter : IMultiValueConverter {
    public static readonly AgentChipTextConverter Instance = new();

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [IReadOnlyList<HarnessOption> options, string vendor, string model, ..]
            ? $"{HostedHarnessCatalog.LabelFor(options, vendor)} · {ModelLabel(vendor, model, values.Count > 3 ? values[3] : null)}"
              + (values.Count > 4 && values[4] is string account ? $" · {account}" : "")
            : "";

    static string ModelLabel(string vendor, string model, object? catalog) =>
        HostedHarnessCatalog.ModelLabelFor(vendor, model,
            catalog is IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>> map ? map.GetValueOrDefault(vendor) : null);
}
