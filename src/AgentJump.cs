using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    // Which agent "Next agent that needs you" goes to (MainWindow.StatusBar.cs). Keys come most urgent first and change
    // when an agent needs you for a new reason. Each is visited once, so agents that keep needing you (an error, an open
    // permission request) don't hide the ones after them; then it starts over.
    public sealed class AgentJump
    {
        readonly HashSet<string> visited = new();

        // current: the agent you're on, if it's in the list. Null when nothing needs you.
        public string Next(IReadOnlyList<string> keys, string current)
        {
            visited.IntersectWith(keys);
            if (current != null) visited.Add(current);
            var next = keys.FirstOrDefault(k => !visited.Contains(k));
            if (next == null)
            {
                visited.Clear();
                next = keys.FirstOrDefault(k => k != current) ?? keys.FirstOrDefault();
            }
            if (next != null) visited.Add(next);
            return next;
        }
    }
}
