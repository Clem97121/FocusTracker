using FocusTracker.App.Views;
using FocusTracker.Data;
using FocusTracker.Domain.Models;
using System;
using System.Windows;

namespace FocusTracker.App.Services
{
    // Показує чи ховає віджет на робочому столі за налаштуваннями цього ПК
    public class DesktopWidgetHost
    {
        private readonly SettingsStore _settings;
        private readonly Action _openMain;
        private DesktopWidget? _widget;
        private bool _stopped;

        public DesktopWidgetHost(SettingsStore settings, Action openMain)
        {
            _settings = settings;
            _openMain = openMain;
            _settings.Changed += OnSettingsChanged;
            Apply(_settings.Current);
        }

        public bool IsVisible => _widget != null;

        public void SetEnabled(bool enabled) => _settings.Update(s => s.WidgetEnabled = enabled);

        private void OnSettingsChanged(AppSettings settings) =>
            Application.Current?.Dispatcher.BeginInvoke(new Action(() => Apply(settings)));

        private void Apply(AppSettings settings)
        {
            if (_stopped) return;
            if (settings.WidgetEnabled)
            {
                if (_widget == null)
                {
                    _widget = new DesktopWidget();
                    _widget.OpenRequested += _openMain;
                    _widget.Closed += (_, _) => _widget = null;
                    _widget.Show();
                }
                else
                {
                    _widget.ApplyTopmost(settings.WidgetTopmost);
                    _widget.ApplyHideOnHover(settings.WidgetHideOnHover);
                    _widget.ApplyStyle(settings.WidgetStyle);
                }
            }
            else
            {
                _widget?.Close();
            }
        }

        // Під час виходу з програми: інакше відкритий віджет не дасть WPF завершитись
        public void Stop()
        {
            _stopped = true;
            _settings.Changed -= OnSettingsChanged;
            _widget?.Close();
        }
    }
}
