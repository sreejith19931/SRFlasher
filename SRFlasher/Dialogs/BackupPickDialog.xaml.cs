using System.Collections.Generic;
using System.Windows;

namespace SRFlasher.Dialogs
{
    /// <summary>
    /// Picks one SRF-boot backup by name. The newest is preselected, but the
    /// user must see and choose it, so a restore never silently takes the
    /// newest set.
    /// </summary>
    public partial class BackupPickDialog : Window
    {
        public string SelectedBackup { get; private set; }

        private BackupPickDialog(IEnumerable<string> backups)
        {
            InitializeComponent();
            foreach (var backup in backups)
                BackupList.Items.Add(backup);
            if (BackupList.Items.Count > 0)
                BackupList.SelectedIndex = 0;
        }

        /// <summary>Returns the chosen backup name, or null when cancelled.</summary>
        public static string Show(Window owner, IEnumerable<string> backups)
        {
            var dialog = new BackupPickDialog(backups);
            if (owner != null && owner.IsLoaded) dialog.Owner = owner;
            return dialog.ShowDialog() == true ? dialog.SelectedBackup : null;
        }

        private void Ok_Click(object sender, RoutedEventArgs e)
        {
            if (BackupList.SelectedItem == null) return;
            SelectedBackup = BackupList.SelectedItem.ToString();
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
