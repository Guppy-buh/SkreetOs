using System.Text.Json;
using SkreetOs;

// Reading messages aloud (src/SpeechText.cs, src/VoiceReader.cs). Silent: speech goes to memory, or is played at volume 0.
static class VoiceTests
{
    static void Is(string actual, string expected, string what)
    {
        if (actual != expected) throw new InvalidOperationException($"Voice: {what}\n expected: {expected}\n actual:   {actual}");
    }

    static ChatMessage Reply(string text, string tool = null) => new()
    {
        Role = "assistant", Text = text, Tools = tool == null ? new() : new() { new ToolCall { Name = tool } }
    };

    public static void Run()
    {
        Is(SpeechText.FromMarkdown("## Result\n\nIt **works** in `App.cs`."), "Result.\nIt works in App.cs.", "headings, bold and code words");
        Is(SpeechText.FromMarkdown("- one\n- two!\n- [x] three"), "one.\ntwo!\nDone: three.", "lists");
        Is(SpeechText.FromMarkdown("Run:\n\n```powershell\nrm -rf x\n```\n\nThen stop."), "Run:\nCode block.\nThen stop.", "code blocks are announced");
        Is(SpeechText.FromMarkdown("See [the docs](https://a.b/c) or https://a.b/d?e=f"), "See the docs or link.", "links");
        Is(SpeechText.FromMarkdown("| A | B |\n|---|---|\n| 1 | 2 |"), "A, B.\n1, 2.", "tables");
        Is(SpeechText.FromMarkdown("All good \u2705 \U0001F389 caf\u00e9 \u65e5\u672c"), "All good caf\u00e9 \u65e5\u672c.", "emoji go, letters stay");
        Is(SpeechText.FromMarkdown("  \n"), "", "blank");

        Is(SpeechText.For(new ChatMessage { Role = "user", Text = "hello" }), "", "your own prompts");
        Is(SpeechText.For(Reply("build output", "shell (exit 0)")), "", "command output");
        Is(SpeechText.For(Reply("", "Read")), "", "tool calls without text");
        Is(SpeechText.For(Reply("Checking now.", "Read")), "Checking now.", "text beside a tool call");
        Is(SpeechText.For(new ChatMessage { Role = "assistant", Speaker = "SkreetOs", Text = "Codex error: a_b_c" }), "Codex error: a_b_c", "notes are literal");

        var saved = JsonSerializer.Serialize(new AppConfig { Voice = new VoiceSettings { Enabled = false, Voice = "X", Rate = 3 } });
        var back = JsonSerializer.Deserialize<AppConfig>(saved).Voice;
        Is($"{back.Enabled} {back.Voice} {back.Rate}", "False X 3", "settings round-trip");
        Is(JsonSerializer.Deserialize<AppConfig>("{}").Voice.Enabled.ToString(), "True", "older config files get the defaults");

        Queue();
        Neural();
    }

    // One queue, in order, whatever the voice. The fake player finishes a message when told to; continuations run inline.
    static void Queue()
    {
        var heard = new List<string>();
        TaskCompletionSource current = null;
        var player = VoiceReader.Player;
        VoiceReader.Settings = new VoiceSettings();
        VoiceReader.Player = (text, s, cancel) =>
        {
            heard.Add(s.Voice + ">" + text.Replace("\n", " "));
            var t = current = new TaskCompletionSource();
            cancel.Register(() => t.TrySetCanceled());
            return t.Task;
        };
        try
        {
            object a = new(), b = new();
            void Expect(string all, string what) { Is(string.Join(" | ", heard), all, what); heard.Clear(); }
            VoiceReader.Read(a, "A", Reply("One."));
            VoiceReader.Read(a, "A", Reply("Two."));
            VoiceReader.Read(b, "B", Reply("Three."));
            VoiceReader.Read(a, "A", Reply("Four."));
            VoiceReader.Read(b, "B", Reply("Five."));
            Expect(">A. One.", "one message at a time");
            VoiceReader.Settings.Voice = "x";
            current.SetResult();
            Expect("x>Two.", "a new voice applies from the next message; the pane's name isn't repeated");
            VoiceReader.Stop(a);
            Expect("x>B. Three.", "muting a pane skips to the next pane's message");
            current.SetException(new InvalidOperationException("no device"));
            Expect("x>B. Five.", "a failure doesn't stop the queue, and the muted pane stays silent");
            VoiceReader.StopAll();
            Is($"{VoiceReader.Speaking}", "False", "stop reading");
            VoiceReader.Read(b, "B", Reply("Six."));
            Expect("x>B. Six.", "reading goes on after a stop");
            var test = VoiceReader.Test();
            Expect("x>This is how SkreetOs reads your messages.", "a test interrupts");
            current.SetException(new InvalidOperationException("no device"));
            Is(test.Result, "no device", "a test reports problems");
            VoiceReader.Settings.Enabled = false;
            VoiceReader.Read(a, "A", Reply("Seven."));
            Expect("", "nothing is read while the voice is off");
        }
        finally { VoiceReader.Settings = null; VoiceReader.Player = player; }
    }

    static void Neural()
    {
        Is(string.Join(" | ", NeuralVoices.Split("Ok. Fine.\nThis is a sentence that is long enough on its own. So is this one, i.e. it has more than forty letters.")),
            "Ok. Fine. This is a sentence that is long enough on its own. | So is this one, i.e. it has more than forty letters.", "sentences");
        var word = new string('x', 1000);
        Is(string.Concat(NeuralVoices.Split(word)), word, "long text is cut, not lost");
        Is($"{NeuralVoices.Split(string.Concat(Enumerable.Repeat("many words, ", 200))).Max(p => p.Length) <= 300}", "True", "long sentences are cut");

        Is(string.Join(", ", NeuralVoices.All.Select(v => v.Name)), "Heart (female), Bella (female), Sarah (female), Michael (male), Fenrir (male), Puck (male)", "the voices");
        Is(NeuralVoices.Find("kokoro:michael").Name + ", " + NeuralVoices.Find("Microsoft Mark").Name + ", " + NeuralVoices.Find(null).Name,
            "Michael (male), Heart (female), Heart (female)", "a removed voice becomes the default");
        Is($"{WaveSpeaker.Louder(0.1f, 3):0.00} {WaveSpeaker.Louder(-0.1f, 3):0.00} {WaveSpeaker.Louder(1f, 3) <= 1f} {WaveSpeaker.Louder(0.3f, 3) > WaveSpeaker.Louder(0.25f, 3)}",
            "0.30 -0.30 True True", "louder, never past full scale");

        if (!NeuralVoices.Installed) { Console.WriteLine("Voice: The voices aren't downloaded (get-voices.ps1), not checked."); return; }
        foreach (var v in NeuralVoices.All)
        {
            int plain = NeuralVoices.GenerateForTest("Open the file.", v).Length;
            var named = NeuralVoices.GenerateForTest("Open the SkreetOs ChatPane xaml file.", v);
            if (plain < 12000 || named.Max(MathF.Abs) < 0.05f) throw new InvalidOperationException("Voice: " + v.Name + " is silent");
            var blocks = named.Select(x => WaveSpeaker.Louder(x, v.Gain)).Chunk(480).Select(b => b.Average(x => (double)x * x)).ToList();
            var level = 10 * Math.Log10(blocks.Where(e => e > blocks.Max() / 1000).Average());
            Console.WriteLine($"  voice: {v.Name} {level:0.0} dBFS");
            if (level is < -16.5 or > -11.5) throw new InvalidOperationException($"Voice: {v.Name} plays at {level:0.0} dBFS, not a normal speech level");
            if (named.Length < plain * 1.5) throw new InvalidOperationException("Voice: " + v.Name + " skips words that aren't in the dictionary");
        }
        Is($"{NeuralVoices.GenerateForTest("\u2026 - !", NeuralVoices.All[0]).Length}", "0", "punctuation alone is silent");

        // Through the real audio device, at volume 0.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { NeuralVoices.SpeakAsync("This sentence takes a few seconds to say out loud.", NeuralVoices.All[0], 0, 0, default).GetAwaiter().GetResult(); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("No audio device")) { Console.WriteLine("Voice: " + ex.Message + " Playback not checked."); return; }
        if (clock.ElapsedMilliseconds < 2000) throw new InvalidOperationException("Voice: playback didn't wait for the sound");
        using var cancel = new CancellationTokenSource(2500);
        clock.Restart();
        try
        {
            NeuralVoices.SpeakAsync(string.Concat(Enumerable.Repeat("This is a long message that is stopped early. ", 30)), NeuralVoices.All[0], 0, 0, cancel.Token).GetAwaiter().GetResult();
            throw new InvalidOperationException("Voice: a cancelled message ended normally");
        }
        catch (OperationCanceledException) { }
        if (clock.ElapsedMilliseconds > 10000) throw new InvalidOperationException($"Voice: stopping took {clock.ElapsedMilliseconds} ms");
        NeuralVoices.Unload();
        if (NeuralVoices.GenerateForTest("Back again.", NeuralVoices.All[1]).Length < 5000) throw new InvalidOperationException("Voice: no speech after unloading");
    }
}
