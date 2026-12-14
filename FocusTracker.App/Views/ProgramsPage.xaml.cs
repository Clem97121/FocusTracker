using FocusTracker.App.ViewModels;
using FocusTracker.Domain.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using System.Windows;
using System.Windows.Controls;

namespace FocusTracker.App.Views
{
    // Застосунки: категорія, час за сьогодні, обмеження й прапорці — в одному рядку
    public partial class ProgramsPage : UserControl
    {
        private readonly ProgramsViewModel _viewModel;

        public ProgramsPage()
        {
            InitializeComponent();

            _viewModel = new ProgramsViewModel(
                App.Services.GetRequiredService<IProgramService>(),
                App.Services.GetRequiredService<IAppUsageStatService>(),
                App.Services.GetRequiredService<IRestrictionService>());
            DataContext = _viewModel;

            foreach (var filter in ProgramsViewModel.Filters)
            {
                var button = new RadioButton
                {
                    Content = filter,
                    GroupName = "ProgramFilter",
                    Style = (Style)FindResource("SectionTabStyle"),
                    IsChecked = filter == _viewModel.Filter,
                };
                button.Checked += (_, _) => _viewModel.Filter = filter;
                FilterBar.Children.Add(button);
            }
        }

        private async void UserControl_Loaded(object sender, RoutedEventArgs e) => await _viewModel.LoadProgramsAsync();

        // Обмеження редагуються на сусідній вкладці
        private void EditLimits_Click(object sender, RoutedEventArgs e)
        {
            if (Application.Current.MainWindow is MainWindow main)
                main.Navigate("apps", 1);
        }
    }
}
