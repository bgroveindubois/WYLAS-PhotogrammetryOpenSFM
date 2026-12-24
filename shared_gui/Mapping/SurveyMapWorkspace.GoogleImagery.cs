using System.ComponentModel;
using System.Diagnostics;

namespace Wylas.Gnss.Desktop.Mapping;

internal sealed partial class SurveyMapWorkspace
{
    private void ShowGoogleImageryRequirements()
    {
        using var dialog = CreateGoogleImageryRequirements();
        dialog.ShowDialog(FindForm());
    }

    internal static Form CreateGoogleImageryRequirements()
    {
        var dialog = new Form
        {
            Text = "Google satellite imagery",
            Icon = DesktopBranding.WindowIcon,
            Font = DesktopTheme.UiFont,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new(554, 326),
            MinimumSize = new(540, 365),
            ShowInTaskbar = false,
            MinimizeBox = false
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(16), ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new(SizeType.Absolute, 33));
        layout.RowStyles.Add(new(SizeType.Absolute, 76));
        layout.RowStyles.Add(new(SizeType.Absolute, 66));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.Absolute, 32));
        layout.Controls.Add(DesktopTheme.PaneHeading("Provider authorization required"), 0, 0);
        layout.Controls.Add(new Label
        {
            Text = "Studio displays OpenStreetMap and provides drafting tools. Google's standard Maps Platform terms restrict use with or near a non-Google map. Google also restricts tracing features from its satellite imagery.",
            Dock = DockStyle.Fill,
            ForeColor = DesktopTheme.TextColor
        }, 0, 1);
        layout.Controls.Add(new Label
        {
            Text = "Authorization needs to cover this Studio workflow. The Map Tiles service also requires a billing-enabled project, credentials and viewport attribution.",
            Dock = DockStyle.Fill,
            ForeColor = DesktopTheme.TextColor
        }, 0, 2);
        var links = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        links.Controls.AddRange([
            ExternalLink("Google Maps Platform terms", "https://cloud.google.com/maps-platform/terms"),
            ExternalLink("Map Tiles policies and attribution", "https://developers.google.com/maps/documentation/tile/policies"),
            ExternalLink("Map Tiles usage and billing", "https://developers.google.com/maps/documentation/tile/usage-and-billing")
        ]);
        layout.Controls.Add(links, 0, 3);
        var closeButton = new Button { Text = "Close", DialogResult = DialogResult.Cancel, Anchor = AnchorStyles.Right, AutoSize = true };
        layout.Controls.Add(closeButton, 0, 4);
        dialog.AcceptButton = closeButton;
        dialog.CancelButton = closeButton;
        dialog.Controls.Add(layout);
        return dialog;

        LinkLabel ExternalLink(string title, string address)
        {
            var link = new LinkLabel { Text = title, AutoSize = true, Margin = new(3, 2, 3, 3), Tag = address };
            link.LinkClicked += (_, _) =>
            {
                try { using var process = Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
                catch (Win32Exception) { MessageBox.Show(dialog, address, title, MessageBoxButtons.OK, MessageBoxIcon.Information); }
            };
            return link;
        }
    }
}
