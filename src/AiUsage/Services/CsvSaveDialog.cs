namespace AiUsage.Services;

/// <summary>The real save-file dialog the exports default to (CSV, or JSON when the suggested name ends in
/// ".json"); tests inject their own path source.</summary>
internal static class CsvSaveDialog
{
    internal static string? Show(string suggestedFileName)
    {
        var json = suggestedFileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = suggestedFileName,
            Filter = LocalizationService.Instance[json ? "Dialog.Filter.Json" : "Dialog.Filter.Csv"],
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}
