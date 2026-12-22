using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OneC.Desktop.Services;

namespace OneC.Desktop.Views;

/// <summary>
/// "Connect" for one base from the 1C launcher list — the old Connector's "Baza ulanishini
/// sozlash" (database-config-modal.tsx:967-1100). Only the login is asked; where the base is and
/// what kind it is come from the launcher list. Before anything is saved the connection is
/// checked once (OneC.Host probe) and a wrong 1C version is corrected automatically, as the old
/// app did (filesystem.rs:3504-3666).
/// </summary>
public static class ConnectDialog
{
    public static async Task<StoredBase?> ShowAsync(XamlRoot root, string name, LauncherBase? launcher, StoredBase? existing)
    {
        var themeSource = root.Content as FrameworkElement;
        bool isServer = existing?.Kind == BaseKind.Server || existing is null && launcher?.Kind == LauncherKind.Server;
        string location = existing?.Location ?? launcher?.Location ?? "";
        var old = existing is null ? BaseStore.OldConnectorLogin(name) : null;       // the old Connector's saved login

        var where = new TextBlock
        {
            Style = (Style)Application.Current.Resources["MetricLabelStyle"], TextWrapping = TextWrapping.Wrap,
            Text = (isServer ? "Server base · " : "File base · ") + location
        };
        // The 1C users this computer has signed in to this base with (1C's own login history), the saved
        // login, the old Connector's — the newest first, already chosen. Then 1C's full user list joins in,
        // the one 1C's login window shows, when the base is on a web server (OneCUsers). Pick or type.
        var known = new System.Collections.ObjectModel.ObservableCollection<string>(new[] { existing?.User, old?.User }
            .Concat(launcher is null ? Array.Empty<string>() : LauncherBases.RecentUsers(launcher))
            .Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase));
        var user = new ComboBox
        {
            Header = "1C user", IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = known.Count > 0 ? "Pick a user or type one" : "e.g. Administrator",
            ItemsSource = known
        };
        if (known.Count > 0) user.SelectedIndex = 0;
        if (launcher is not null)
            _ = Task.Run(() => OneCUsers.FromServerAsync(launcher)).ContinueWith(t =>
            {
                if (t.Result.Count == 0) return;
                foreach (var n in t.Result)
                    if (!known.Contains(n, StringComparer.OrdinalIgnoreCase)) known.Add(n);
                user.PlaceholderText = "Pick a user or type one";
            }, TaskScheduler.FromCurrentSynchronizationContext());
        var pwd = new PasswordBox
        {
            Header = "Password",
            Password = old?.Password ?? "",
            PlaceholderText = existing is null ? "" : "Leave empty to keep the saved password"
        };
        var noPwd = new CheckBox { Content = "No password" };
        noPwd.Checked += (_, _) => pwd.IsEnabled = false;
        noPwd.Unchecked += (_, _) => pwd.IsEnabled = true;
        // The 1C versions installed here (the engine's own list), «Automatic» first. Nothing to type.
        var installs = BaseStore.InstalledPlatforms();
        var version = new ComboBox { Header = "1C version", HorizontalAlignment = HorizontalAlignment.Stretch };
        version.Items.Add(new ComboBoxItem { Content = "Automatic", Tag = "" });
        foreach (var v in installs) version.Items.Add(new ComboBoxItem { Content = v, Tag = v });
        // Only this app's own saved version is preselected. The old Connector's comVersion can be stale (khanchapan
        // kept 8.3.18 after the base moved to 8.3.27, and 8.3.18 then signs in and hangs), so a new connect starts
        // on Automatic, which retries with the version 1C names when it is the wrong one.
        string? saved = existing?.PlatformVersion;
        version.SelectedItem = version.Items.OfType<ComboBoxItem>().FirstOrDefault(i => saved is { Length: > 0 } && (string)i.Tag == saved)
                               ?? version.Items[0];
        var versionHelp = new TextBlock
        {
            Style = (Style)Application.Current.Resources["MetricLabelStyle"], TextWrapping = TextWrapping.Wrap,
            Text = installs.Count == 0
                ? "No 1C is installed on this computer (none with its COM connector). Install 1C:Enterprise first."
                : "Automatic finds the version this base needs and saves it. Pick one only if 1C asks for it."
        };
        var busy = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
        var busyText = new TextBlock { Style = (Style)Application.Current.Resources["MetricLabelStyle"], TextWrapping = TextWrapping.Wrap };
        busy.Children.Add(new ProgressBar { IsIndeterminate = true });
        busy.Children.Add(busyText);
        var error = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, IsTextSelectionEnabled = true,
            Foreground = themeSource is null ? null : Controls.ThemeBrushes.Get(themeSource, "BadBrush")
        };

        var form = new StackPanel { Spacing = 12, Width = 420, Children = { where, user, pwd, noPwd, version, versionHelp, busy, error } };
        var dlg = new ContentDialog
        {
            XamlRoot = root,
            Title = existing is null ? $"Connect “{name}”" : $"Change login for “{name}”",
            Content = new ScrollViewer { Content = form, MaxHeight = 560 },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = themeSource?.ActualTheme ?? ElementTheme.Default
        };

        void Fail(string text) { error.Text = text; error.Visibility = Visibility.Visible; }

        StoredBase? result = null;
        string trying = "";
        var started = DateTime.UtcNow;
        // The check can take minutes on a file base: count the seconds so the dialog never looks frozen.
        var ticker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        ticker.Tick += (_, _) =>
        {
            int s = (int)(DateTime.UtcNow - started).TotalSeconds;
            busyText.Text = $"Connecting to 1C {trying}… {s} s" +
                            (s >= 20 ? "\n1C is still opening the base. The first open of a copied base can take a few minutes." : "");
        };
        dlg.PrimaryButtonClick += async (sender, args) =>
        {
            var deferral = args.GetDeferral();
            started = DateTime.UtcNow;
            ticker.Start();
            try
            {
                error.Visibility = Visibility.Collapsed;
                // Typed text, else the picked item (an editable ComboBox may not mirror a pick into Text).
                string login = (user.Text is { Length: > 0 } typedUser ? typedUser : user.SelectedItem as string ?? "").Trim();
                if (login.Length == 0) { Fail("Enter the 1C user."); args.Cancel = true; return; }
                string password = noPwd.IsChecked == true ? ""
                    : pwd.Password.Length == 0 && existing is not null ? SavedPassword(existing) : pwd.Password;

                var b = new StoredBase
                {
                    Name = name,
                    Kind = isServer ? BaseKind.Server : BaseKind.File,
                    Server = existing?.Server ?? launcher?.Server ?? "",
                    Ref = existing?.Ref ?? launcher?.Ref ?? "",
                    FilePath = existing?.FilePath ?? launcher?.FilePath ?? "",
                    User = login
                };

                dlg.IsPrimaryButtonEnabled = false;
                busy.Visibility = Visibility.Visible;
                var installed = BaseStore.InstalledPlatforms().ToList();
                string ver = (version.SelectedItem as ComboBoxItem)?.Tag is string { Length: > 0 } picked ? picked : DefaultVersion(installed);
                var tried = new List<string>();
                while (true)
                {
                    tried.Add(ver);
                    trying = ver;
                    busyText.Text = $"Connecting to 1C {ver}…";
                    JsonElement r;
                    // A file base can stall for minutes in 1C's own engine (MIGRATION_STATUS 5.7).
                    // C10: the same login the engine already uses for this base is checked on the engine's own
                    // session (no second process on the base); anything else by a one-shot probe that is never killed.
                    bool sameAsHosted = existing is not null && existing.User == login && existing.PlatformVersion == ver
                                        && password == SavedPassword(existing);
                    using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
                        r = await App.Supervisor.CheckAsync(name, b.ConnectionString(password), ver, sameAsHosted, cts.Token);
                    if (r.GetProperty("ok").GetBoolean())
                    {
                        b.PasswordProtected = BaseStore.Protect(password);
                        b.PlatformVersion = ver;
                        result = b;
                        return;
                    }
                    string code = r.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                    string message = r.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                    // A version mismatch names the version 1C wants: retry once with it if it is installed.
                    if (tried.Count < 3 && WantedVersion(message, installed, tried) is { } next) { ver = next; continue; }
                    Fail(Friendly(code, message, installed));
                    args.Cancel = true;
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                Fail($"1C {trying} did not answer within 2 minutes. The check goes on in the background (it is not stopped " +
                     "by force, which could damage the base); Save again later to see its answer. If the base opens in 1C " +
                     "itself with another version, pick that version once this check has ended.");
                args.Cancel = true;
            }
            catch (InvalidOperationException ex) { Fail(ex.Message); args.Cancel = true; }
            finally
            {
                ticker.Stop();
                busy.Visibility = Visibility.Collapsed;
                dlg.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        return await dlg.ShowAsync() == ContentDialogResult.Primary ? result : null;
    }

    private static string SavedPassword(StoredBase b)
    {
        try { return BaseStore.Unprotect(b.PasswordProtected); }
        catch (System.Security.Cryptography.CryptographicException) { return ""; }
    }

    /// <summary>The version the other connected bases use (one engine process serves them all), else the newest installed.</summary>
    private static string DefaultVersion(List<string> installed) =>
        App.Bases.Bases.GroupBy(x => x.PlatformVersion).Where(g => installed.Contains(g.Key))
           .OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault()
        ?? installed.LastOrDefault() ?? "8.3.15.1565";

    /// <summary>
    /// A mismatch error names the version 1C wants ("versions of client and server are different
    /// (8.3.15 - 8.3.18)", or "version X or above"). Returns an installed version from the message
    /// that was not tried yet; for "or above", the newest installed one at least that high.
    /// </summary>
    private static string? WantedVersion(string message, List<string> installed, List<string> tried)
    {
        // 1C names a version with 3 or 4 parts ("8.3.17 or above" from a file base): a 3-part one means any build of it.
        var named = Regex.Matches(message, @"\d+\.\d+\.\d+(?:\.\d+)?").Select(x => x.Value).Where(v => !tried.Contains(v)).ToList();
        if (named.Count == 0) return null;
        if (named.Select(n => installed.Where(i => !tried.Contains(i)).LastOrDefault(i => i == n || i.StartsWith(n + ".", StringComparison.Ordinal)))
                 .FirstOrDefault(i => i is not null) is { } exact) return exact;
        bool orAbove = Regex.IsMatch(message, "or (above|higher|later)|или выше|и выше", RegexOptions.IgnoreCase);
        if (!orAbove) return null;
        var min = Version.Parse(named[0]);
        return installed.Where(v => Version.Parse(v) >= min && !tried.Contains(v)).OrderBy(Version.Parse).LastOrDefault();
    }

    private static string Friendly(string code, string message, List<string> installed)
    {
        var named = Regex.Matches(message, @"\d+\.\d+\.\d+(?:\.\d+)?").Select(x => x.Value)
                         .FirstOrDefault(v => !installed.Any(i => i == v || i.StartsWith(v + ".", StringComparison.Ordinal)));
        bool versionError = named is not null && (message.Contains("верси", StringComparison.OrdinalIgnoreCase) ||
                                                  message.Contains("version", StringComparison.OrdinalIgnoreCase));
        if (versionError) return $"This base needs 1C {named}, which is not installed on this computer. 1C said: {message}";
        return code switch
        {
            "auth" => "Wrong 1C user or password.",
            "license" => "1C has no free license for this computer. 1C said: " + message,
            "path" => "The base's folder was not found, or it is not a 1C base.",
            "permission" => "Windows denied access to the base. 1C said: " + message,
            "network" => "The 1C server did not answer. 1C said: " + message,
            _ => "1C refused the connection: " + message
        };
    }
}
