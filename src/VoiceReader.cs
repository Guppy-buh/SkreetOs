using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // Reads new chat pane messages aloud, with SkreetOs's own voices (NeuralVoices.cs).
    // They work offline: no message text leaves the PC. One queue for every pane: messages are read one after another,
    // in the order they arrive, each with the voice chosen when its turn comes. UI thread only.
    public static class VoiceReader
    {
        sealed class Message
        {
            public object Owner;
            public string Text;
            public readonly CancellationTokenSource Cancel = new();
            public readonly TaskCompletionSource<string> Ended = new();   // why it couldn't be spoken, or null
        }

        static readonly List<Message> waiting = new();   // the one being read, then those still to be read
        static bool reading;
        static object lastOwner;        // whose message was queued last: a different pane's name is said first

        static VoiceSettings settings;
        internal static VoiceSettings Settings { get => settings ?? App.Config.Voice; set => settings = value; }   // set by tests
        internal static Func<string, VoiceSettings, CancellationToken, Task> Player = Play;                        // replaced by tests

        // A message that just arrived in a pane.
        public static void Read(object owner, string name, ChatMessage message)
        {
            if (App.Snapshot || !Settings.Enabled) return;
            var text = SpeechText.For(message);
            if (text == "") return;
            if (Settings.SayPaneName && !ReferenceEquals(owner, lastOwner)) text = name + ".\n" + text;
            lastOwner = owner;
            Queue(owner, text);
        }

        // Settings → "Test voice": speaks even while reading is off. Returns what went wrong, or null.
        public static Task<string> Test()
        {
            StopAll();
            return Queue(null, "This is how SkreetOs reads your messages.").Ended.Task;
        }

        static Message Queue(object owner, string text)
        {
            var m = new Message { Owner = owner, Text = text };
            waiting.Add(m);
            if (!reading) ReadWaiting();
            return m;
        }

        static async void ReadWaiting()
        {
            reading = true;
            while (waiting.Count > 0)
            {
                var m = waiting[0];
                string problem = null;
                try { await Player(m.Text, Settings, m.Cancel.Token); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { problem = ex.Message; }   // e.g. no audio device: the chat carries on silently
                waiting.Remove(m);
                m.Ended.TrySetResult(problem);
            }
            reading = false;
        }

        static Task Play(string text, VoiceSettings s, CancellationToken cancel) =>
            NeuralVoices.SpeakAsync(text, NeuralVoices.Find(s.Voice), s.Rate, s.Volume, cancel);

        // Stops this pane's messages, including the one being read. Other panes' messages are still read.
        public static void Stop(object owner) => Drop(waiting.Where(m => ReferenceEquals(m.Owner, owner)).ToList());

        public static void StopAll() => Drop(waiting.ToList());

        static void Drop(List<Message> dropped)
        {
            lastOwner = null;   // the next message says whose it is again
            foreach (var m in dropped) waiting.Remove(m);   // all first: cancelling can start the next message
            foreach (var m in dropped) { m.Cancel.Cancel(); m.Ended.TrySetResult(null); }
        }

        public static bool Speaking => waiting.Count > 0;
    }
}
