using System.Windows.Controls;
using FocusTracker.App.ViewModels;

namespace FocusTracker.App.Views
{
    public partial class StatsPage : UserControl
    {
        public StatsPage()
        {
            InitializeComponent();
            DataContext = new StatsDashboardViewModel();
        }
    }
}
