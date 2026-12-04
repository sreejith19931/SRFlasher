using System.Windows;
using System.Windows.Input;

namespace SRFlasher.Dialogs
{
    /// <summary>
    /// Asks which root manager the user wants installed when no staged
    /// patched image names one. One press on a manager = the choice; the
    /// caller then runs the check/download/install flow for that manager.
    /// </summary>
    public partial class ManagerPickDialog : Window
    {
        public string ManagerName { get; private set; }

        private ManagerPickDialog()
        {
            InitializeComponent();
            Loaded += (s, e) => BtnKernelSU.Focus();
        }

        /// <summary>Opens the dialog. Returns the chosen manager's name, or
        /// null when the user cancelled.</summary>
        public static string Show(Window owner)
        {
            var dlg = new ManagerPickDialog { Owner = owner };
            return dlg.ShowDialog() == true ? dlg.ManagerName : null;
        }

        private void Pick_Click(object sender, RoutedEventArgs e)
        {
            ManagerName = (sender as FrameworkElement)?.Tag as string;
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
