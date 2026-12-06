using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AiUsage.Services;
using AiUsage.Stats;

namespace AiUsage.Views;

/// <summary>The right-click menu of a project in the top projects panel and in the breakdown chart (while it
/// is grouped by project): give it a name of your own, count it into another project, or take those
/// merges back. Display only: the stored rows keep their folder paths.</summary>
public partial class StatsWindow
{
    private void WireProjectMenus()
    {
        TopProjectsChart.ContextMenu = new ContextMenu();
        TopProjectsChart.ContextMenuOpening += (_, e) =>
        {
            var index = TopProjectsChart.RowIndexAtPoint(Mouse.GetPosition(TopProjectsChart));
            OpenProjectMenu(TopProjectsChart.ContextMenu, e, _viewModel.ProjectKeyOfTopRow(index));
        };

        Chart.ContextMenu = new ContextMenu();
        Chart.ContextMenuOpening += (_, e) =>
            OpenProjectMenu(Chart.ContextMenu, e, _viewModel.ProjectKeyOfBar(Chart.HoverIndex));
    }

    /// <summary>Fills <paramref name="menu"/> for <paramref name="projectKey"/>; no project under the pointer
    /// (the pooled "no project" row, a model bar, empty space) means no menu.</summary>
    internal void OpenProjectMenu(ContextMenu menu, ContextMenuEventArgs e, string? projectKey)
    {
        if (projectKey is null)
        {
            e.Handled = true;
            return;
        }

        FillProjectMenu(menu, projectKey);
    }

    /// <summary>The entries of a project's menu: rename, merge with another project, separate again.</summary>
    internal void FillProjectMenu(ContextMenu menu, string projectKey)
    {
        var loc = LocalizationService.Instance;
        menu.Items.Clear();

        var rename = new MenuItem { Header = loc["Stats.Project.Rename"] };
        rename.Click += (_, _) => RenameProject(projectKey);
        menu.Items.Add(rename);

        var merge = new MenuItem { Header = loc["Stats.Project.MergeWith"] };
        foreach (var choice in _viewModel.MergeChoicesFor(projectKey))
        {
            var target = choice.FullPath;
            var entry = new MenuItem { Header = choice.ShortLabel.Replace("_", "__", StringComparison.Ordinal) };
            entry.Click += (_, _) => _ = _viewModel.MergeProjectAsync(projectKey, target);
            merge.Items.Add(entry);
        }

        merge.IsEnabled = merge.Items.Count > 0;
        menu.Items.Add(merge);

        if (_viewModel.HasManualMergesInto(projectKey))
        {
            var separate = new MenuItem { Header = loc["Stats.Project.Separate"] };
            separate.Click += (_, _) => _ = _viewModel.SeparateProjectAsync(projectKey);
            menu.Items.Add(separate);
        }
    }

    private void RenameProject(string projectKey)
    {
        if (ProjectRenameDialog.Ask(this, _viewModel.ProjectLabelOf(projectKey)) is { } name)
            _ = _viewModel.RenameProjectAsync(projectKey, name);
    }
}
