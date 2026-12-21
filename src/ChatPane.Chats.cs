using System.Linq;

namespace SkreetOs
{
    // The pane's chat in the history database (Store.Chats.cs). Its id is saved with the pane and stays when SkreetOs restarts or
    // the CLI starts a new session; New chat, or another chat from history, is another id.
    public partial class ChatPane
    {
        public string ChatUid { get; private set; } = SkreetStore.NewUid();

        // Nothing was sent or opened yet: not a chat to remember.
        bool HasChat => Chat.Messages.Any(m => m.IsUser) || (Chat.SessionId ?? pendingSessionId) != null;

        void SwitchChat(string uid)
        {
            if (uid == ChatUid) return;
            var old = ChatUid;
            ChatUid = uid;
            SkreetStore.Try(s => s.CloseChat(old));
        }

        // used: a turn is starting or has just ended.
        internal void SaveChat(bool used = false)
        {
            if (!HasChat) return;
            // A chat that will continue as a copy still has the original's session, which belongs to another chat.
            bool original = forkNext && (!Busy || Chat.SessionId == originalId);
            var row = new ChatRow(ChatUid, Tool)
            {
                Name = CustomName, Model = Model ?? Chat.Messages.LastOrDefault(m => !m.IsUser && !string.IsNullOrEmpty(m.Model))?.Model,
                Title = ChatRow.TitleOf(Chat.Messages.FirstOrDefault(m => m.IsUser)?.Text), SessionId = original ? null : Chat.SessionId ?? pendingSessionId,
                Folder = Folder, TaskId = TaskId, AgentId = TaskAgentId
            };
            SkreetStore.Try(s => s.SaveChat(row, used));
            if (paneClosed) CloseChat();   // the turn that closing the pane stopped has just ended
        }

        internal void CloseChat() => SkreetStore.Try(s => s.CloseChat(ChatUid));
    }
}
