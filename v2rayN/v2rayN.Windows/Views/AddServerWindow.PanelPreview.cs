using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace v2rayN.Views;

public partial class AddServerWindow
{
    internal void BindPanelPreview(ProfileItem profile, Action showOriginalParameters)
    {
        ViewModel = new AddServerViewModel(profile);
        cmbCoreType.ItemsSource = Global.CoreTypes.Append(profile.CoreType?.ToString() ?? "").Distinct().ToArray();
        cmbNetwork.ItemsSource = Global.Networks.Append(profile.Network).Distinct().ToArray();

        foreach (var action in new[] { btnSave, btnGUID, btnGUID5, btnFetchCert, btnFetchCertChain })
        {
            action.IsEnabled = false;
            action.Visibility = Visibility.Collapsed;
        }
        btnSave.IsDefault = false;
        btnCancel.Content = "关闭";
        var originalParameters = new Button
        {
            Content = "原始参数",
            MinWidth = btnSave.MinWidth,
            Style = btnSave.Style,
        };
        originalParameters.Click += (_, _) => showOriginalParameters();
        if (btnSave.Parent is StackPanel footer)
        {
            footer.Children.Insert(0, originalParameters);
        }
        MakePreviewFieldsReadOnly(this);
        Loaded += (_, _) => Title = $"{profile.ConfigType} · 节点配置（只读）";
    }

    private static void MakePreviewFieldsReadOnly(DependencyObject container)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(container).OfType<DependencyObject>())
        {
            switch (child)
            {
                case TextBox textBox:
                    textBox.IsReadOnly = true;
                    break;
                case ComboBox or ToggleButton:
                    ((Control)child).IsEnabled = false;
                    break;
                default:
                    MakePreviewFieldsReadOnly(child);
                    break;
            }
        }
    }
}
