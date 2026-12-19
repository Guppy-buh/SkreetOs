using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    public partial class MainWindow
    {
        // Called on the UI thread. Only grouped counts leave the app.
        string DockSnapshot()
        {
            var open = panes.Select(p => p.Chat.SessionId).OfType<string>().ToHashSet();
            var rows = panes.Select(p => (Provider: p.ToolName, Tone: p.Tone))
                .Concat(last.Sessions.Where(s => s.Kind == "chat" && s.Tone.HasValue && !open.Contains(s.Id))
                    .Select(s => (Provider: s.SourceName, Tone: s.Tone.Value)));
            return JsonSerializer.Serialize(rows.GroupBy(r => r).Select(g => new
            {
                provider = g.Key.Provider, tone = g.Key.Tone.ToString(), count = g.Count()
            }));
        }

        internal async Task ServeDockAsync(CancellationToken stopping)
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream("SkreetOs.StreamDock.v1", PipeDirection.InOut,
                        1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                    using var writer = new StreamWriter(pipe) { AutoFlush = true };
                    var command = new byte[1];
                    while (true)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                        deadline.CancelAfter(10000);
                        if (await pipe.ReadAsync(command, deadline.Token).ConfigureAwait(false) == 0 || command[0] > 1) break;
                        var show = command[0] == 1;
                        var json = await Dispatcher.InvokeAsync(() =>
                        {
                            if (show) ((App)System.Windows.Application.Current).ShowWindow();
                            return DockSnapshot();
                        }, System.Windows.Threading.DispatcherPriority.Background, deadline.Token);
                        await writer.WriteLineAsync(json.AsMemory(), deadline.Token).ConfigureAwait(false);
                        await Task.Delay(150, stopping).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("Stream Dock: " + ex.Message);
                    await Task.Delay(500).ConfigureAwait(false);
                }
            }
        }
    }
}
