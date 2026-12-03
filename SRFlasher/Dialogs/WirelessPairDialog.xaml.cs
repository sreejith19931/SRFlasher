using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;

namespace SRFlasher.Dialogs
{
    /// <summary>
    /// The wireless-debugging pair + connect dialog. adb 11+ needs two
    /// addresses: the pairing address (IP:pair-port, valid only while the
    /// phone's pairing screen is open) with its 6-digit code, then the
    /// connect address (IP:debug-port, stable while wireless debugging is
    /// on). Returns true when the user confirmed; the addresses are then
    /// read off the instance's properties.
    /// </summary>
    public partial class WirelessPairDialog : Window
    {
        private static readonly Regex AddressRegex =
            new Regex(@"^\[?[0-9A-Fa-f:.]+\]?:[0-9]{3,5}$", RegexOptions.Compiled);

        public string PairAddress { get; private set; }
        public string PairCode { get; private set; }
        public string ConnectAddress { get; private set; }

        private WirelessPairDialog()
        {
            InitializeComponent();

            // Same light inline dialect as ConfirmDialog: "!!" lines are bold.
            var secondaryBrush = (System.Windows.Media.Brush)FindResource("TextSecondary");
            MessageText.Inlines.Clear();
            foreach (var line in new[]
            {
                "Pair the PC with the phone once; the connection then stays up",
                "while Wireless debugging is on.",
                " ",
                "!!1. On the phone open Wireless debugging and tap",
                "!!   'Pair device with pairing code'.",
                "2. Copy the IP:PORT and the 6-digit code into the first two",
                "   boxes (they change every time you open that screen).",
                "3. The connect address on the phone's Wireless debugging",
                "   screen is prefilled from the pairing IP — fix the port if",
                "   it differs.",
            })
            {
                if (MessageText.Inlines.Count > 0)
                    MessageText.Inlines.Add(new System.Windows.Documents.LineBreak());
                if (line.Length == 0)
                    MessageText.Inlines.Add(new System.Windows.Documents.Run(" ")
                    { FontSize = 6, Foreground = secondaryBrush });
                else if (line.StartsWith("!!"))
                    MessageText.Inlines.Add(new System.Windows.Documents.Run(line.Substring(2))
                    { FontWeight = FontWeights.Bold, Foreground = FindResource("TextPrimary") as System.Windows.Media.Brush });
                else
                    MessageText.Inlines.Add(new System.Windows.Documents.Run(line) { Foreground = secondaryBrush });
            }

            Loaded += (s, e) => PairAddressBox.Focus();
        }

        /// <summary>Opens the dialog. Returns the dialog when the user
        /// confirmed (read PairAddress / PairCode / ConnectAddress off it),
        /// or null when they cancelled.</summary>
        public static WirelessPairDialog Show(Window owner)
        {
            var dlg = new WirelessPairDialog { Owner = owner };
            return dlg.ShowDialog() == true ? dlg : null;
        }

        private void Confirm_Click(object sender, RoutedEventArgs e)
        {
            var pair = (PairAddressBox.Text ?? "").Trim();
            var code = (PairCodeBox.Text ?? "").Trim();
            var connect = (ConnectAddressBox.Text ?? "").Trim();

            if (!AddressRegex.IsMatch(pair))
            {
                PairHint.Text = "The pairing address must look like 192.168.1.20:41235 — copy it exactly from the phone's pairing screen.";
                return;
            }
            if (!Regex.IsMatch(code, "^[0-9]{6}$"))
            {
                PairHint.Text = "The pairing code is exactly 6 digits.";
                return;
            }
            if (!AddressRegex.IsMatch(connect))
            {
                PairHint.Text = "The connect address must look like 192.168.1.20:38521 — it is on the phone's Wireless debugging screen.";
                return;
            }

            PairAddress = pair;
            PairCode = code;
            ConnectAddress = connect;
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        }
    }
}
