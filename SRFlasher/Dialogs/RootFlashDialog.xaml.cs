using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SRFlasher.Dialogs
{
    /// <summary>
    /// The v1.2 root-flash confirm dialog: shows what the boot-image header
    /// detected, states the target partition in plain words, and lets the
    /// user override the partition before anything is written. Returns the
    /// chosen partition name, or null when the user cancels (any close path
    /// counts as cancel — flashing root is never the default).
    /// </summary>
    public partial class RootFlashDialog : Window
    {
        private RootFlashDialog(string title, string message, string detectedPartition,
            string activeSlot, bool bothSlots)
        {
            InitializeComponent();

            TitleText.Text = title;
            Title = title;

            // Same light inline dialect as ConfirmDialog: "!!" lines are bold.
            var secondaryBrush = (System.Windows.Media.Brush)FindResource("TextSecondary");
            var primaryBrush = (System.Windows.Media.Brush)FindResource("TextPrimary");
            MessageText.Inlines.Clear();
            foreach (var line in message.Split('\n'))
            {
                if (MessageText.Inlines.Count > 0)
                    MessageText.Inlines.Add(new System.Windows.Documents.LineBreak());
                if (line.Length == 0)
                    MessageText.Inlines.Add(new System.Windows.Documents.Run(" ")
                    { FontSize = 6, Foreground = secondaryBrush });
                else if (line.StartsWith("!!"))
                    MessageText.Inlines.Add(new System.Windows.Documents.Run(line.Substring(2))
                    { FontWeight = FontWeights.Bold, FontSize = 15, Foreground = primaryBrush });
                else
                    MessageText.Inlines.Add(new System.Windows.Documents.Run(line) { Foreground = secondaryBrush });
            }

            // Partition choices with plain-language labels; the detection is
            // the preselected default.
            var choices = new List<PartitionChoice>
            {
                new PartitionChoice("init_boot",
                    "init_boot — root ramdisk (Magisk; Android 13+ A/B)"),
                new PartitionChoice("boot",
                    "boot — kernel + ramdisk (KernelSU on some kernels, APatch)"),
            };
            PartitionBox.ItemsSource = choices;
            PartitionBox.DisplayMemberPath = nameof(PartitionChoice.Label);
            PartitionBox.SelectedValuePath = nameof(PartitionChoice.Partition);
            PartitionBox.SelectedValue = detectedPartition ?? "init_boot";

            PartitionHint.Text = detectedPartition == null
                ? "The image header could not be read — the default came from the file name. Verify it is right."
                : "Detected from the image header itself — change only if you know exactly why.";

            var slot = string.IsNullOrWhiteSpace(activeSlot) ? "" : activeSlot.Trim().TrimStart('_').ToUpperInvariant();
            _slotSuffix = slot.Length == 1 ? " (SLOT " + slot + ")" : "";
            _bothSlots = bothSlots;
            PartitionBox.SelectionChanged += (s, e) => UpdateFlashCaption();
            UpdateFlashCaption();

            Loaded += (s, e) => CancelButton.Focus();
        }

        private readonly string _slotSuffix = "";
        private readonly bool _bothSlots;

        private void UpdateFlashCaption()
        {
            var partition = PartitionBox.SelectedValue as string ?? "init_boot";
            ConfirmButton.Content = _bothSlots
                ? "FLASH ROOT IMAGE (BOTH SLOTS)"
                : "FLASH ROOT IMAGE → " + partition.ToUpperInvariant() + _slotSuffix;
        }

        public class PartitionChoice
        {
            public string Partition { get; }
            public string Label { get; }
            public PartitionChoice(string partition, string label)
            {
                Partition = partition;
                Label = label;
            }
        }

        /// <summary>
        /// Show the dialog; returns the chosen partition ("init_boot" or
        /// "boot") or null when cancelled.
        /// </summary>
        public static string Show(Window owner, string title, string message,
            string detectedPartition, string activeSlot, bool bothSlots = false)
        {
            var dialog = new RootFlashDialog(title, message, detectedPartition, activeSlot, bothSlots);
            if (owner != null && owner.IsLoaded)
                dialog.Owner = owner;
            else
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            return dialog.ShowDialog() == true
                ? dialog.PartitionBox.SelectedValue as string
                : null;
        }

        private void Confirm_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        }
    }
}
