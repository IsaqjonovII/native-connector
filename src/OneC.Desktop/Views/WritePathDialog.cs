using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OneC.Cloud;

namespace OneC.Desktop.Views;

/// <summary>
/// «1C writes» for one infobase: which program carries AIBA's writes into this 1C base. Two paths, both supported:
/// <b>relay</b> — live, through the Tauri Connector's socket; <b>native</b> — this app, each send live or queued
/// (written when the computer is back). The switch is AIBA's (tenant admin); AIBA checks first (preflight) and says why
/// when it refuses — nothing is switched then. Same route and words as the web «1C yozuvlari» page.
/// </summary>
public static class WritePathDialog
{
    public const string Relay = "relay", Native = "native";

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    // End-user words (owner, 2026-10-23): what happens to a document, never which program carries it.
    public static string Label(string path) => path == Native ? "Right away or later" : "Right away only";

    public static string Hint(string path) => path == Native
        ? "Written at once while the 1C computer is on. If it is off, the document waits and is written by itself when the computer is back on."
        : "The document is written to 1C at once. If the 1C computer is off, it is not sent.";

    /// <summary>AIBA's preflight checks in the user's words; an unknown check keeps its own name.</summary>
    private static string CheckText(string? name) => name switch
    {
        "writer" or "writer_set" => "A user to write as is chosen",
        "connector_recent" => "AIBA Connector on the 1C computer ran in the last 5 minutes",
        "connector_is_writer" => "AIBA Connector on the 1C computer is signed in as that user and is up to date",
        "relay_connector_offline" or "old_connector_offline" => "No second AIBA Connector is connected to this base",
        "no_hr_writes" => "No HR documents (hire, dismissal, leave) went to this base in the last 90 days — they work only with «Right away only» for now",
        _ => name ?? "check"
    };

    private static RadioButton Option(string path) => new()
    {
        GroupName = "path", Tag = path,
        Content = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = Label(path), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                new TextBlock { Text = Hint(path), TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["MetricLabelStyle"] }
            }
        }
    };

    public static async Task<bool> ShowAsync(XamlRoot root, OneCRecord record, string companyId)
    {
        var themeSource = root.Content as FrameworkElement;
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "How should documents go to 1C?" };
        var relay = Option(Relay);
        var native = Option(Native);
        var checks = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
        var form = new StackPanel { Spacing = 12, Width = 460, Children = { status, relay, native, checks } };
        var dlg = new ContentDialog
        {
            XamlRoot = root,
            Title = $"Writing to 1C — {record.Name}",
            Content = new ScrollViewer { Content = form, MaxHeight = 560 },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
            RequestedTheme = themeSource?.ActualTheme ?? ElementTheme.Default
        };

        string current = Relay;
        string? writer = null;
        bool switched = false;
        void Pick(object s, RoutedEventArgs e) =>
            dlg.IsPrimaryButtonEnabled = (s as RadioButton)?.Tag is string p && p != current;
        relay.Checked += Pick;
        native.Checked += Pick;

        dlg.Opened += async (_, _) =>
        {
            try
            {
                var h = await App.Cloud.WriteHealthAsync(record.Id, companyId);
                current = CloudClient.WritePathOf(h);
                writer = Text(h?["writer"]);
                status.Text = $"How should documents go to 1C? Now: {Label(current)}.";
                (current == Native ? native : relay).IsChecked = true;
            }
            catch (Exception ex) when (ex is CloudException or HttpRequestException or TaskCanceledException)
            {
                status.Text = "Couldn't load this setting. Check the connection to AIBA and try again.";
            }
        };

        dlg.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            args.Cancel = true;                                    // stays open: shows what happened
            string want = native.IsChecked == true ? Native : Relay;
            checks.Children.Clear();
            checks.Visibility = Visibility.Collapsed;
            dlg.IsPrimaryButtonEnabled = false;
            try
            {
                // Writes from this computer go out as the signed-in user unless AIBA already named a writer.
                var r = await App.Cloud.SetWritePathAsync(record.Id, companyId, want,
                                                          want == Native ? writer ?? App.Cloud.Session?.UserId : null);
                current = CloudClient.WritePathOf(r);
                status.Text = $"Saved. Now: {Label(current)}.";
                switched = true;
            }
            catch (CloudException ex) when (ex.Status == 409 && ex.Body?["checks"] is JsonArray list)
            {
                status.Text = "Can't change it yet:";
                foreach (var c in list.OfType<JsonObject>())
                {
                    bool ok = c["ok"]?.GetValue<bool>() == true;
                    checks.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"{(ok ? "✓" : "✗")} {CheckText(Text(c["name"]))}" });
                }
                checks.Visibility = Visibility.Visible;
                dlg.IsPrimaryButtonEnabled = true;
            }
            catch (CloudException ex) when (ex.Status == 403)
            {
                status.Text = "Only an administrator of your AIBA account can change this.";
            }
            catch (Exception ex) when (ex is CloudException or HttpRequestException or TaskCanceledException)
            {
                status.Text = "Not saved. Check the connection to AIBA and try again.";
                dlg.IsPrimaryButtonEnabled = true;
            }
            finally { deferral.Complete(); }
        };

        await dlg.ShowAsync();
        return switched;
    }
}
