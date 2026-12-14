using System.Collections.ObjectModel;
using FocusTracker.Mobile.Platforms.Android;
using FocusTracker.Mobile.Services;

namespace FocusTracker.Mobile.Pages;

// Спільний чат із Коучем: ті самі повідомлення, що на сторінці «Коуч» на ПК
public class ChatPage : ContentPage
{
    public record ChatItem(string Header, string Text, bool FromUser)
    {
        public LayoutOptions Alignment => FromUser ? LayoutOptions.End : LayoutOptions.Start;
        public Color Background => FromUser ? Color.FromArgb("#2A3A55") : Color.FromArgb("#26252B");
    }

    private readonly CoachClient _client = new();
    private readonly ObservableCollection<ChatItem> _items = new();
    private readonly HashSet<long> _shown = new();
    private readonly CollectionView _list;
    private readonly Entry _input = new() { Placeholder = "Напишіть Коучу…", ReturnType = ReturnType.Send };
    private readonly Button _send = new() { Text = "➤", WidthRequest = 56 };
    private readonly Button _photo = new() { Text = "📷", WidthRequest = 48 };
    private readonly Button _voice = new() { Text = "🎤", WidthRequest = 48 };
    private readonly Button _whatNow = new() { Text = "Що мені зараз робити?" };
    private readonly Label _status = new() { TextColor = Colors.Gray, FontSize = 13 };
    private long _lastId;
    private bool _sending;
    private IDispatcherTimer? _timer;

    public ChatPage()
    {
        Title = "Коуч";
        _list = new CollectionView
        {
            ItemsSource = _items,
            ItemTemplate = new DataTemplate(() =>
            {
                var header = new Label { FontSize = 11, TextColor = Color.FromArgb("#A3A0AA") };
                header.SetBinding(Label.TextProperty, nameof(ChatItem.Header));
                var text = new Label { FontSize = 15, TextColor = Colors.White };
                text.SetBinding(Label.TextProperty, nameof(ChatItem.Text));
                var bubble = new Border
                {
                    Padding = new Thickness(12, 8),
                    Margin = new Thickness(0, 4),
                    StrokeThickness = 0,
                    StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 12 },
                    MaximumWidthRequest = 320,
                    Content = new VerticalStackLayout { Spacing = 2, Children = { header, text } },
                };
                bubble.SetBinding(View.HorizontalOptionsProperty, nameof(ChatItem.Alignment));
                bubble.SetBinding(BackgroundColorProperty, nameof(ChatItem.Background));
                return bubble;
            }),
        };

        _send.Clicked += async (_, _) => await SendAsync(_input.Text);
        _input.Completed += async (_, _) => await SendAsync(_input.Text);
        _whatNow.Clicked += async (_, _) => await SendAsync("Що мені зараз робити?");
        _photo.Clicked += async (_, _) => await SendPhotoAsync();
        _voice.Clicked += async (_, _) => await DictateAsync();

        var grid = new Grid
        {
            Padding = 12,
            RowSpacing = 8,
            RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto) },
        };
        grid.Add(new VerticalStackLayout { Spacing = 6, Children = { _whatNow, _status } }, 0, 0);
        grid.Add(_list, 0, 1);
        grid.Add(new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions = { new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
            Children = { _photo, _voice.Column(1), _input.Column(2), _send.Column(3) },
        }, 0, 2);
        Content = grid;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            foreach (var message in await _client.RecentAsync())
                Add(message);
            ScrollToEnd();
        }
        catch (Exception ex)
        {
            _status.Text = $"Не вдалося завантажити розмову: {ex.Message}";
        }

        // Поки чат відкрито, підтягуємо нові повідомлення (і з ПК теж)
        _timer = Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(15);
        _timer.Tick += async (_, _) => await PollAsync();
        _timer.Start();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _timer?.Stop();
    }

    private void Add(CoachMessage message)
    {
        _lastId = Math.Max(_lastId, message.Id);
        if (!_shown.Add(message.Id)) return;

        var at = message.CreatedAtUtc.ToLocalTime();
        var time = at.Date == DateTime.Today ? at.ToString("HH:mm") : at.ToString("dd.MM HH:mm");
        var header = message.Role == "user"
            ? (message.Kind == "event" ? $"Подія · {time}" : $"Ви · {time}")
            : message.Kind switch
            {
                "focus" => $"Коуч · {time} · фокус-режим",
                "plan" => $"Коуч · {time} · план",
                "review" => $"Коуч · {time} · підсумок дня",
                _ => $"Коуч · {time}",
            };
        _items.Add(new ChatItem(header, message.Text, message.Role == "user"));
    }

    private async Task PollAsync()
    {
        try
        {
            var messages = await _client.AfterAsync(_lastId);
            foreach (var message in messages)
                Add(message);
            if (messages.Count > 0) ScrollToEnd();
        }
        catch
        {
            // Без мережі спробуємо наступного разу
        }
    }

    // Голосове повідомлення: розпізнаний текст дописується в поле вводу, щоб його можна було виправити
    // чи продиктувати ще шматок; надсилається кнопкою ➤
    private async Task DictateAsync()
    {
        if (_sending) return;
        var activity = Platform.CurrentActivity;
        if (activity == null) return;
        if (!VoiceInput.IsAvailable(activity))
        {
            _status.Text = "На телефоні немає розпізнавання мовлення: встановіть або увімкніть застосунок Google.";
            return;
        }
        try
        {
            var text = await VoiceInput.ListenAsync(activity);
            if (string.IsNullOrWhiteSpace(text)) return;
            var current = _input.Text?.TrimEnd();
            _input.Text = string.IsNullOrEmpty(current) ? text : $"{current} {text}";
            _status.Text = "Перевірте текст і натисніть ➤";
        }
        catch (Exception ex)
        {
            _status.Text = $"Не вдалося розпізнати голос: {ex.Message}";
        }
    }

    // Фото їжі (чи будь-чого) для Коуча; текст з поля вводу йде підписом
    private async Task SendPhotoAsync()
    {
        if (_sending) return;
        var source = await DisplayActionSheetAsync("Фото для Коуча", "Скасувати", null, "Камера", "Галерея");
        if (source is not ("Камера" or "Галерея")) return;
        try
        {
            // Зменшене фото: моделі вистачає 1024 px, а база не роздувається
            var options = new MediaPickerOptions { MaximumWidth = 1024, MaximumHeight = 1024, CompressionQuality = 75, RotateImage = true };
            FileResult? file;
            if (source == "Камера")
            {
                if (!MediaPicker.Default.IsCaptureSupported)
                {
                    _status.Text = "Камера недоступна на цьому телефоні.";
                    return;
                }
                file = await MediaPicker.Default.CapturePhotoAsync(options);
            }
            else
            {
                file = (await MediaPicker.Default.PickPhotosAsync(new MediaPickerOptions
                {
                    MaximumWidth = 1024, MaximumHeight = 1024, CompressionQuality = 75, RotateImage = true, SelectionLimit = 1,
                })).FirstOrDefault();
            }
            if (file == null) return;

            await using var stream = await file.OpenReadAsync();
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            var bytes = memory.ToArray();
            // Камера в .NET 10 інколи віддає PNG замість JPEG — тип беремо з самих байтів
            var mime = bytes.Length > 4 && bytes[0] == 0x89 && bytes[1] == 0x50 ? "image/png" : "image/jpeg";
            var caption = _input.Text?.Trim();
            await SendAsync(string.IsNullOrEmpty(caption) ? "📷 Фото" : $"📷 {caption}", $"data:{mime};base64,{Convert.ToBase64String(bytes)}");
        }
        catch (PermissionException)
        {
            _status.Text = "Немає дозволу на камеру: увімкніть його в налаштуваннях телефона.";
        }
        catch (Exception ex)
        {
            _status.Text = $"Не вдалося додати фото: {ex.Message}";
        }
    }

    private async Task SendAsync(string? text, string? image = null)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text) || _sending) return;

        _sending = true;
        _send.IsEnabled = _whatNow.IsEnabled = _photo.IsEnabled = _voice.IsEnabled = false;
        _input.Text = "";
        _status.Text = "Думаю…";
        try
        {
            var id = await _client.SendAsync(text, image);
            await PollAsync();
            var processed = await _client.WaitProcessedAsync(id, TimeSpan.FromSeconds(90));
            _status.Text = processed == null
                ? "Відповіді поки немає, вона прийде сюди, щойно Коуч відповість."
                : processed.Status == "error" ? $"Не вдалося отримати відповідь: {processed.Error}" : "";
            await PollAsync();
        }
        catch (Exception ex)
        {
            _status.Text = $"Не вдалося надіслати: {ex.Message}";
        }
        finally
        {
            _sending = false;
            _send.IsEnabled = _whatNow.IsEnabled = _photo.IsEnabled = _voice.IsEnabled = true;
        }
    }

    private void ScrollToEnd()
    {
        if (_items.Count > 0)
            _list.ScrollTo(_items.Count - 1, position: ScrollToPosition.End, animate: false);
    }
}
