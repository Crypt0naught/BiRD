using System.Text;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestBackupScheduleSelfTest
{
    internal static async Task Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-backup-schedule-" + Guid.NewGuid().ToString("N"));
        BetterRemoteDesktop.Identity.ProtectDirectory(root);
        string folder = Path.Combine(root, "backups");
        var now = new DateTimeOffset(2026, 11, 7, 1, 0, 0, TimeSpan.Zero);
        int written = 0; bool fail = false;
        Task<byte[]> Export(string phrase, CancellationToken ct)
        {
            Check(phrase == "synthetic backup passphrase", "schedule uses its protected passphrase");
            if (fail) throw new IOException("Synthetic destination failure");
            written++; return Task.FromResult(Encoding.UTF8.GetBytes("synthetic archive " + written));
        }
        using (var schedule = new NestBackupSchedule(root, Export, () => now, TimeZoneInfo.Utc))
        {
            Check(schedule.Status() is { Enabled: false, Hour: 2, Minute: 0, Keep: 14, HasPassphrase: false }, "default is daily 2 AM with 14 retained backups, disabled until configured");
            var configured = schedule.Save(new("save", true, folder, Passphrase: "synthetic backup passphrase"));
            Check(configured.NextRun == now.AddHours(1) && configured.HasPassphrase, "local schedule calculates the next 2 AM run");
            Check(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(root, "backup-settings.bin"))).Contains("synthetic backup passphrase"), "settings do not store the passphrase in plaintext");
            await schedule.Tick(); Check(written == 0, "scheduler does not run before the selected time");
            now = now.AddHours(2); await schedule.Tick();
            Check(written == 1 && schedule.Status().LastSuccess == now && File.Exists(schedule.Status().LastFile), "missed time catches up once and saves atomically");
            await schedule.Tick(); Check(written == 1, "repeated ticks do not duplicate the same scheduled backup");
            File.WriteAllText(Path.Combine(folder, "manual.birdbackup"), "unrelated");
            File.WriteAllText(Path.Combine(folder, "BiRD-Nest-other-installation.birdbackup"), "unrelated");
            schedule.Save(new("save", true, folder, Keep: 2));
            now = now.AddMinutes(1); await schedule.RunNow(); now = now.AddMinutes(1); await schedule.RunNow();
            Check(Directory.GetFiles(folder, "*.birdbackup").Length == 4 && File.Exists(schedule.Status().LastFile), "retention keeps the newest backup and only rotates this installation's generated files");
            fail = true; now = now.AddMinutes(1); await schedule.RunNow();
            Check(schedule.Status().LastError?.Contains("Synthetic") == true && Directory.GetFiles(folder, "*.birdbackup").Length == 4 &&
                Directory.GetFiles(folder, "*.partial").Length == 0, "failure is visible and preserves completed backups");
            fail = false; now = now.AddMinutes(16); await schedule.Tick();
            Check(schedule.Status().LastError is null, "failed scheduled backup retries and clears its error on success");
            schedule.Save(new("save", false, folder, Keep: 2)); now = now.AddDays(2); int count = written; await schedule.Tick();
            Check(written == count && schedule.Status().NextRun is null, "disabling the schedule stops automatic backups");
            await schedule.RunNow(); Check(written == count + 1, "Back up now works with automatic scheduling disabled");
            try { schedule.Save(new("save", true, "relative/path")); throw new Exception("Relative backup path accepted"); } catch (ArgumentException) { Check(true, "relative destinations are rejected"); }
            try { schedule.Save(new("save", true, @"\\server\share")); throw new Exception("Network backup path accepted"); } catch (ArgumentException) { Check(true, "network destinations remain outside the local-backup scope"); }
        }
        using (var reopened = new NestBackupSchedule(root, Export, () => now, TimeZoneInfo.Utc))
            Check(reopened.Status() is { Enabled: false, Keep: 2, HasPassphrase: true, LastSuccess: not null }, "settings and last result survive a Nest restart");
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var spring = NestBackupSchedule.NextRun(new DateTimeOffset(2026, 3, 8, 6, 0, 0, TimeSpan.Zero), 2, 0, eastern);
        Check(spring == new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero), "nonexistent daylight-saving 2 AM runs at the next valid local time");
        var fall = NestBackupSchedule.NextRun(new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero), 1, 30, eastern);
        var afterFall = NestBackupSchedule.NextRun(fall.AddMinutes(1), 1, 30, eastern);
        Check(fall == new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero) && afterFall.Date > fall.Date, "ambiguous daylight-saving times schedule only one backup");
        Console.WriteLine("Scheduled backup self-test passed.");
    }
    private static void Check(bool pass, string message) { if (!pass) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
