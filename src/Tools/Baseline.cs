using System;
using System.IO;
using System.Threading;

namespace Ice {
    class Baseline {
        private static int Main(string[] args) {
            Local.ConfigureFromArgs(args);
            Directory.CreateDirectory(Local.Data);
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            int error = 0;
            foreach (string letter in RealDriveProvider.Instance.GetDriveLetters()) {
                string drive = letter + @":\";
                try {
                    var sc = new Scan();
                    Snapshot s = sc.Run(drive);
                    Snapshot check = Snapshot.LatestSafe(drive, 2).Value;
                    Console.WriteLine(
                        drive + " files=" + s.Files
                        + " | dirs=" + check.Sizes.Count
                        + " | items=" + check.Items.Count
                        + " | free=" + Local.Size(check.Free)
                        + " | skipped=" + check.Skips
                        + " | links=" + check.Links
                        + " | duration=" + check.ScanDurationMs + "ms"
                        + " | hashed=" + Local.Size(Math.Max(0, check.HashedBytes)));
                } catch (Exception e) {
                    Local.LogError("Baseline " + drive, e);
                    Console.WriteLine(e.ToString());
                    error = 1;
                }
            }
            return error;
        }
    }
}
