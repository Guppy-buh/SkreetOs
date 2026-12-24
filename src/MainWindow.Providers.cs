using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace SkreetOs
{
    // Whether Claude, Codex, Gemini and OpenCode are signed in (ProviderStatus.cs), on Settings → Connections and beside each helper
    // model, and the helper models' order and on/off switches (Settings → Context → Helper models).
    public partial class MainWindow
    {
        static readonly TimeSpan SignInsFresh = TimeSpan.FromMinutes(2);   // opening a page again sooner doesn't ask again
        readonly Dictionary<string, ProviderState> signIns = new();        // missing = still checking
        readonly Dictionary<string, TextBlock> signInTexts = new();        // Connections, by provider id
        readonly Dictionary<string, TextBlock> helperSignInTexts = new();  // Context → Helper models
        DateTime signInsCheckedAt;
        bool checkingSignIns;

        void InitProviders()
        {
            foreach (var p in SkreetOs.Providers.All)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                row.Children.Add(new TextBlock { Text = p.Name, Width = 130 });
                if (p is OpenCodeProvider)
                {
                    // Not on PATH with OpenCode Desktop, and in Work it needs Work's folders: so the whole command, to paste.
                    var copy = new Button
                    {
                        Style = (Style)FindResource("Quiet"), Content = "Copy sign-in command", FontSize = 12, VerticalAlignment = VerticalAlignment.Top,
                        ToolTip = "Paste it into a PowerShell terminal to connect a provider, such as OpenRouter, for this profile. OpenCode asks for the key there; SkreetOs never sees it."
                    };
                    copy.Click += (s, e) =>
                    {
                        if (OpenCodeProvider.SignInCommand() is not string command) return;
                        try { Clipboard.SetText(command); copy.Content = "Copied"; } catch (System.Runtime.InteropServices.ExternalException) { copy.Content = "Clipboard is busy, try again"; }
                    };
                    DockPanel.SetDock(copy, Dock.Right);
                    row.Children.Add(copy);
                }
                row.Children.Add(signInTexts[p.Id] = new TextBlock { TextWrapping = TextWrapping.Wrap });
                SignInRows.Children.Add(row);
            }
            ShowSignIns();
            ConnectionsScroll.IsVisibleChanged += (s, e) => { if (ConnectionsScroll.IsVisible) RefreshSignIns(force: false); };
        }

        void SignInCheck_Click(object sender, RoutedEventArgs e) => RefreshSignIns(force: true);

        // Asks every CLI at the same time, off the UI thread, and shows each answer as it arrives.
        async void RefreshSignIns(bool force)
        {
            if (checkingSignIns || (!force && DateTime.UtcNow - signInsCheckedAt < SignInsFresh)) return;
            checkingSignIns = true;
            SignInCheckBtn.IsEnabled = false;
            signIns.Clear();
            ShowSignIns();
            try
            {
                await Task.WhenAll(SkreetOs.Providers.All.Select(async p =>
                {
                    signIns[p.Id] = await ProviderStatus.Check(p.Id);
                    ShowSignIns();
                }));
            }
            finally
            {
                signInsCheckedAt = DateTime.UtcNow;
                checkingSignIns = false;
                SignInCheckBtn.IsEnabled = true;
            }
        }

        void ShowSignIns()
        {
            foreach (var texts in new[] { signInTexts, helperSignInTexts })
                foreach (var (id, text) in texts)
                {
                    signIns.TryGetValue(id, out var state);
                    var label = state?.Label ?? "Checking…";
                    // Connections has room for the reason; a helper row shows it as a tooltip.
                    text.Text = texts == signInTexts && state?.Detail != null ? label + " · " + state.Detail : label;
                    text.ToolTip = state?.Detail;
                    text.SetResourceReference(TextBlock.ForegroundProperty,
                        state?.State == SignIn.SignedIn ? "Text" : state?.State == SignIn.SignedOut ? "Warning" : "Muted");
                }
        }

        // The helper models in the order they're tried, each with a switch, its sign-in status and up/down buttons.
        // focus: after a move, the keyboard stays on the button that was pressed.
        void FillHelperRows(StackPanel rows, HelperSettings helpers, (string Id, int By)? focus = null)
        {
            rows.Children.Clear();
            helperSignInTexts.Clear();
            void Save() { try { App.Config.Save(); } catch { } }
            var names = new Dictionary<string, string> { ["claude"] = "Claude · Haiku", ["codex"] = "Codex · low effort", ["gemini"] = "Gemini · Flash-Lite" };
            var none = new TextBlock
            {
                Text = "All helper models are off, so prompts get no live status and new tasks aren't named for you.",
                FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0)
            };
            none.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
            void ShowNone() => none.Visibility = HelperModels.Ids.Any(helpers.IsOn) ? Visibility.Collapsed : Visibility.Visible;

            for (var i = 0; i < helpers.Order.Count; i++)
            {
                var id = helpers.Order[i];
                var name = names.GetValueOrDefault(id, id);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };

                Button up = null, down = null;
                Button Mover(string glyph, string tip, int by, bool enabled)
                {
                    var b = new Button
                    {
                        Style = (Style)FindResource("Quiet"), IsEnabled = enabled, ToolTip = tip, VerticalAlignment = VerticalAlignment.Center,
                        Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10 }
                    };
                    AutomationProperties.SetName(b, tip + ": " + name);
                    b.Click += (s, e) => { helpers.Move(id, by); Save(); FillHelperRows(rows, helpers, (id, by)); };
                    return b;
                }
                row.Children.Add(up = Mover("\uE70E", "Move up", -1, i > 0));
                row.Children.Add(down = Mover("\uE70D", "Move down", 1, i < helpers.Order.Count - 1));

                var on = new CheckBox { Content = name, IsChecked = helpers.IsOn(id), MinWidth = 190, Margin = new Thickness(8, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
                on.Click += (s, e) => { helpers.Turn(id, on.IsChecked == true); Save(); ShowNone(); };
                row.Children.Add(on);
                row.Children.Add(helperSignInTexts[id] = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                rows.Children.Add(row);

                if (focus is { } f && f.Id == id)
                {
                    var pressed = f.By < 0 ? up : down;
                    var target = pressed.IsEnabled ? pressed : f.By < 0 ? down : up;   // it reached the top or bottom
                    target.Loaded += (s, e) => target.Focus();
                }
            }
            rows.Children.Add(none);
            ShowNone();
            ShowSignIns();
            RefreshSignIns(force: false);
        }
    }
}
