using System;

namespace SkreetOs
{
    // Task numbers (docs/SYNC.md 6.3).
    public sealed partial class SkreetStore
    {
        // The number for the prefix's next task. Only inside CreateTask's transaction.
        long NextNumber(string prefix)
        {
            var number = (long)Db.Scalar("SELECT MAX(next_number) FROM projects WHERE prefix=?", prefix);
            while (Db.Scalar("SELECT 1 FROM tasks WHERE key=?", KeyOf(prefix, number)) != null) number++;
            return number;
        }

        static string KeyOf(string prefix, long number) => $"{prefix}-{number:000}";
    }
}
