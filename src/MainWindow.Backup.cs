using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SkreetOs
{
    // Settings → Connections → App settings → daily backup of skreetos.db (DbBackup.cs): the switch, the last backup
    // time and any error. The refresh timer calls MaybeBackUpDatabase, also while SkreetOs is in the tray.
    public partial class MainWindow
    {
        static readonly TimeSpan BackupRetryEvery = TimeSpan.FromHours(1);
        DateTime nextBackupTry = DateTime.UtcNow.AddMinutes(1);   // not while SkreetOs is still starting
        bool backingUp;
        string backupError;   // why the latest try failed; null = it worked, or there hasn't been one

        void InitBackupSettings()
        {
            BackupCheck.IsChecked = App.Config.DailyBackup;
            ShowBackupStatus();
        }

        void Backup_Click(object sender, RoutedEventArgs e)
        {
            App.Config.DailyBackup = BackupCheck.IsChecked == true;
            try { App.Config.Save(); }
            catch (Exception ex) { MessageBox.Show(this, "Could not save the setting: " + ex.Message); }
            if (!App.Config.DailyBackup) backupError = null;
            nextBackupTry = DateTime.UtcNow;
            ShowBackupStatus();
            MaybeBackUpDatabase();
        }

        async void MaybeBackUpDatabase()
        {
            if (App.Snapshot || backingUp || !App.Config.DailyBackup || DateTime.UtcNow < nextBackupTry) return;
            backingUp = true;
            try
            {
                if (!DbBackup.IsDue(DbBackup.LastBackup(DbBackup.DefaultPath), DateTime.UtcNow)) return;
                ShowBackupStatus();
                await Task.Run(() => DbBackup.Run(SkreetStore.DefaultPath, DbBackup.DefaultPath));
                backupError = null;
            }
            catch (Exception ex)
            {
                backupError = $"The backup at {DateTime.Now:t} failed: {ex.Message}";
                nextBackupTry = DateTime.UtcNow + BackupRetryEvery;
            }
            finally
            {
                backingUp = false;
                ShowBackupStatus();
            }
        }

        void ShowBackupStatus()
        {
            DateTime? last = null;
            try { last = DbBackup.LastBackup(DbBackup.DefaultPath); } catch { }
            BackupStatus.Text = backingUp ? "Backing up now…"
                : last is DateTime t ? $"Last backup: {t.ToLocalTime():g} · {DbBackup.DefaultPath}"
                : "No backup yet.";
            BackupError.Text = backupError == null ? "" :
                backupError + (last == null ? "" : " The last good copy was kept.") + " SkreetOs tries again within an hour.";
            BackupError.Visibility = backupError == null ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
