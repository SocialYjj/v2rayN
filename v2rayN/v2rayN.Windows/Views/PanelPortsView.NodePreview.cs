using System.Text.Json;
using System.Windows.Controls;
using ServiceLib.Services.Panel;
using v2rayN.Panel;

namespace v2rayN.Views;

public partial class PanelPortsView
{
    private void OpenNodeFromRow(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || e.OriginalSource is FrameworkElement { DataContext: PortEditor or CoreOption or GroupCell })
        {
            return;
        }

        if (sender is DataGridRow { Item: TargetRow { Category: "node", Target: { } target } })
        {
            e.Handled = true;
            ShowNodePreview(target);
        }
    }

    private void OpenSelectedNode(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is { Category: "node", Target: { } target })
        {
            ShowNodePreview(target);
        }
    }

    private void ShowNodePreview(PanelTarget target)
    {
        if (_busy || _closed || _workspace is not { } workspace)
        {
            return;
        }
        var preview = PanelNodePreview.Create(workspace.Snapshot, target);
        var owner = Window.GetWindow(this);
        if (preview.Profile is not { } profile)
        {
            ShowOriginalParameters(preview, owner);
            return;
        }

        var dialog = new AddServerWindow { Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.BindPanelPreview(profile, () => ShowOriginalParameters(preview, dialog));
        dialog.ShowDialog();
    }

    private void ShowOriginalParameters(PanelNodePreview preview, Window? owner)
    {
        var details = new TextBox
        {
            IsReadOnly = true,
            Text = preview.Configuration.Count > 0
                ? preview.Configuration.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
                : "此节点没有可显示的内核参数。",
            AcceptsReturn = true,
            Padding = new Thickness(8),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var close = new Button
        {
            Content = "关闭",
            IsCancel = true,
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            MinWidth = 80,
            Style = (Style)FindResource("DefButton"),
        };
        var content = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(close, Dock.Bottom);
        content.Children.Add(close);
        content.Children.Add(details);
        var dialog = new Window
        {
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Title = $"{preview.Target.Name} · 原始参数",
            Width = 840,
            Height = 620,
            Content = content,
        };
        dialog.ShowDialog();
    }
}
