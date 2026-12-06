using System.Globalization;
using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.Stats;

/// <summary>The readable texts of a stored deletion: what its selection was, and the line under it.</summary>
internal static class TrimRuleText
{
    /// <summary>The text a PC is shown under: "This PC" for this PC's own rows (the empty label), else the label itself.</summary>
    internal static string MachineLabel(string machine) =>
        machine.Length == 0 ? LocalizationService.Instance["Trim.Dialog.ThisPc"] : machine;

    /// <summary>The name of the PC the rows are filed under <paramref name="machine"/>: "This PC" for the own rows
    /// (the empty label), the name of the imported PC with that id, else "Unknown PC".</summary>
    internal static string MachineName(string machine, IEnumerable<ImportedMachine> known)
    {
        if (machine.Length == 0)
            return MachineLabel(machine);

        var match = known.FirstOrDefault(entry => entry.Id == machine);
        return match is not null ? match.Name : LocalizationService.Instance["Settings.Machine.Unknown"];
    }

    /// <summary>"Codex · 3/1/2026 to 3/31/2026 · Project X": only the fields the rule names, in the same
    /// order as the dialog; a rule that names none reads "All data".</summary>
    internal static string Summary(TrimRule rule, Func<string, string>? machineLabel = null)
    {
        var loc = LocalizationService.Instance;
        var parts = new List<string>();
        if (rule.Provider is { } provider)
            parts.Add(StatsViewModel.ProviderDisplayNames.GetValueOrDefault(provider, provider));

        string Day(DateOnly day) => day.ToString("d", CultureInfo.CurrentCulture);
        if (rule.From is { } from && rule.To is { } to)
            parts.Add(loc.Format("Trim.Summary.Range", Day(from), Day(to)));
        else if (rule.From is { } onlyFrom)
            parts.Add(loc.Format("Trim.Summary.From", Day(onlyFrom)));
        else if (rule.To is { } onlyTo)
            parts.Add(loc.Format("Trim.Summary.To", Day(onlyTo)));

        if (rule.Project is { } project)
            parts.Add(ProjectLabels.IsFullPath(project) ? ProjectLabels.Name(project) : project);
        if (rule.Model is { } model)
            parts.Add(ModelDisplayNames.Resolve(model));
        if (rule.Machine is { } machine)
            parts.Add((machineLabel ?? MachineLabel)(machine));

        return parts.Count == 0 ? loc["Trim.Summary.Everything"] : TextCompose.PairAll(parts);
    }
}
