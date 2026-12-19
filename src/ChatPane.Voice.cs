using System;
using System.Windows;

namespace SkreetOs
{
    // Reading this pane's new messages aloud (VoiceReader.cs). The header's speaker button mutes just this pane.
    public partial class ChatPane
    {
        public bool VoiceMuted { get; private set; }   // saved as PaneState.Muted
        public event Action<ChatPane> VoiceMutedChanged;

        // Every message that arrives while the pane is open comes through here. Earlier chats loaded from
        // history don't (OpenSession), so reopening a chat never reads it out again.
        void AddLive(ChatSession chat, ChatMessage m)
        {
            chat.Messages.Add(m);
            if (chat == Chat && !VoiceMuted && !paneClosed) VoiceReader.Read(this, PaneName, m);
        }

        void Voice_Click(object sender, RoutedEventArgs e)
        {
            VoiceMuted = !VoiceMuted;
            if (VoiceMuted) VoiceReader.Stop(this);
            UpdateVoiceButton();
            VoiceMutedChanged?.Invoke(this);
        }

        // Only there while the voice is on (Settings → Connections → Voice).
        public void UpdateVoiceButton()
        {
            VoiceBtn.Visibility = App.Config?.Voice?.Enabled == true ? Visibility.Visible : Visibility.Collapsed;
            VoiceBtn.Content = VoiceMuted ? "\uE74F" : "\uE767";
            VoiceBtn.ToolTip = VoiceMuted ? "Muted: click to read this pane's new messages aloud" : "Reading new messages aloud: click to stop and mute this pane";
            System.Windows.Automation.AutomationProperties.SetName(VoiceBtn, VoiceMuted ? "Unmute voice" : "Mute voice");
        }
    }
}
