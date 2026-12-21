// Settings → Connections → SkreetOs hub in the real MainWindow, shown off-screen with a made-up database:
//   dotnet run --project tests -- --sync-pairing --live <folder for pictures>
// Never reads or writes your settings, database or Credential Manager, and connects to nothing.
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkreetOs;

static class SyncCardLive
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("SkreetOs hub card: " + message);
        Console.WriteLine("  ok  " + message);
    }

    public static void Run(string dir, SkreetStore personal)
    {
        dir = Directory.CreateDirectory(dir).FullName;
        Exception error = null;
        var thread = new Thread(() => { try { Show(dir, personal); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException(error.ToString());
        Console.WriteLine("SkreetOs hub card checks passed.");
    }

    static void Show(string dir, SkreetStore personal)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        using var scratch = new ScratchFolder();
        AppConfig.FilePath = Path.Combine(scratch.Path, "config.json");
        App.Snapshot = true;   // no saved panes, schedules, tray or database
        App.Config = AppConfig.Load();
        CatLive.MakeApp();
        Themes.Current.Apply(new AppearanceSettings(), save: false);
        var w = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
        w.Show();
        T Named<T>(string name) where T : class => w.FindName(name) as T ?? throw new InvalidOperationException("no " + name);
        void Set(string field, object value) => typeof(MainWindow).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(w, value);
        void Settle()
        {
            var frame = new DispatcherFrame();
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.7) };
            t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
            t.Start();
            Dispatcher.PushFrame(frame);
        }
        var card = Named<Border>("SyncCard");
        void Shoot(string name)
        {
            card.BringIntoView();
            Settle();
            var image = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            image.Render((Visual)w.Content);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var f = File.Create(Path.Combine(dir, name + ".png"));
            png.Save(f);
        }

        Named<TabControl>("Tabs").SelectedItem = Named<TabItem>("ConnectionsTab");
        Shoot("not-paired");
        var text = Named<TextBlock>("SyncText");
        Check(card.IsVisible && text.Text.StartsWith("Not paired.") && Named<StackPanel>("SyncLinkRow").IsVisible, "says it isn't paired and takes a link");

        // A made-up link of a Work hub on a Personal PC. It's refused before anything is sent, so the vault and the address are never used.
        Set("sync", new SyncPc(personal, () => Profile.Personal, () => new string('a', 32), null, () => null, _ => throw new InvalidOperationException("nothing may be saved")));
        var before = personal.Binding();
        Named<TextBox>("SyncLinkBox").Text = $"skreetos-pair://100.64.0.10:8388/#kind=Work&profile={new string('b', 32)}&key={new string('C', 64)}&code=ABCD-EFGH";
        Named<Button>("SyncPairBtn").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Shoot("wrong-profile");
        Check(text.Text.Contains("Work") && text.Text.Contains("Personal") && ((SolidColorBrush)text.Foreground).Color == ((SolidColorBrush)w.FindResource("Danger")).Color, "refuses it: " + text.Text);
        Check(Named<TextBox>("SyncLinkBox").Text == "" && personal.Binding() == before && card.IsEnabled, "keeps neither the link nor a pairing, and can be used again");

        Set("syncProblem", null);
        Set("syncOffer", new SyncOffer(Profile.Personal, "100.64.0.10:8387", 3, 1204, 1));
        typeof(MainWindow).GetMethod("RenderSync", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(w, null);
        Shoot("question");
        Check(Named<StackPanel>("SyncAsk").IsVisible && !Named<StackPanel>("SyncLinkRow").IsVisible && Named<TextBlock>("SyncAskText").Text.Contains("1 chat now"), "asks before it pairs");
        w.Close();
    }
}
