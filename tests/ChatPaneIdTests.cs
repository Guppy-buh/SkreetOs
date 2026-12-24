using System.Windows.Threading;
using SkreetOs;

// A real chat pane keeps its chat's lasting id (ChatPane.Chats.cs). Never shown, no CLI started, scratch database only. Makes the
// process's one WPF application, so it runs last; other checks that need one run on its thread (also).
static class ChatPaneIdTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Chat pane ids: " + message);
    }

    public static void Run(string temp, Action also = null)
    {
        Exception error = null;
        var thread = new Thread(() => { try { Panes(temp); also?.Invoke(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException(error.ToString());
    }

    static void Panes(string temp)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var dir = Directory.CreateDirectory(Path.Combine(temp, "pane ids")).FullName;
        AppConfig.FilePath = Path.Combine(dir, "config.json");
        App.Snapshot = true;
        App.Config = AppConfig.Load();
        CatLive.MakeApp();
        Themes.Current.Apply(new AppearanceSettings(), save: false);
        SkreetStore.Open(Path.Combine(dir, "skreetos.db"));
        var store = SkreetStore.Shared;
        try
        {
            object One(string sql, params object[] args) => store.Db.Scalar(sql, args);
            var pane = new ChatPane(1, dir);
            pane.SaveChat();
            Check(SkreetStore.IsUid(pane.ChatUid) && (long)One("SELECT COUNT(*) FROM chats") == 0, "an empty pane has an id, and nothing to remember");

            // As LaunchAgent does for New agent: settings first, then the first message.
            pane.ApplyState(new PaneState { Tool = "codex", Folder = dir, Name = "ALP-001" });
            var started = pane.ChatUid;
            pane.Chat.Messages.Add(new ChatMessage { Role = "user", Text = "Look at these files.\n\nAttached files:\n- " + Path.Combine(dir, "photo.jpg") });
            pane.Chat.SessionId = "session-1";
            pane.SaveChat(used: true);
            Check((string)One("SELECT title FROM chats WHERE uid=?", started) == "Look at these files.", "its chat is saved, without the photo's path");
            var saved = pane.GetState();
            Check(saved.ChatId == started, "and the id is saved with the pane");

            var again = new ChatPane(2, dir);
            again.ApplyState(saved);
            Check(again.ChatUid == started && again.GetState().ChatId == started, "after a restart it's the same chat");
            saved.ChatId = null;   // saved by the previous build
            var older = new ChatPane(3, dir);
            older.ApplyState(saved);
            Check(older.ChatUid == started, "a pane saved without the id finds it by its session");

            pane.NewChat();
            Check(pane.ChatUid != started && One("SELECT closed_at FROM chats WHERE uid=?", started) != null, "New chat is another chat, and the old one is closed");
            again.SaveChat();
            Check(One("SELECT closed_at FROM chats WHERE uid=?", started) == null, "unless another pane still has it open");

            // Picked from history: the same chat again. Active elsewhere: it goes on as a copy, which is a new chat.
            SessionInfo Session(DateTime updated) => new() { Id = "session-1", Source = "codex", Title = "x", Project = dir, Updated = updated };
            pane.OpenSession(Session(DateTime.UtcNow.AddDays(-1)));
            Check(pane.ChatUid == started, "reopened from history");
            pane.OpenSession(Session(DateTime.UtcNow));
            Check(pane.ChatUid != started, "a copy has its own id");
            pane.SaveChat();
            Check(One("SELECT session_id FROM chats WHERE uid=?", pane.ChatUid) == null && store.ChatUidFor("codex", "session-1") == started, "and doesn't take the original's session");

            StatusMenuTests.RunPane(store, dir);   // needs the application made above
        }
        finally { store.Dispose(); }
    }
}
