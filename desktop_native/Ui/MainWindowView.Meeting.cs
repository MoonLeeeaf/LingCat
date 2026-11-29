using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using LingCat.ClientProtocol.Client;
using LingCat.LiveKit.Core;
using LingCat.LiveKit.MewUI;
using LingCat_Desktop.Services;
using MewUI.Material.Controls;
using SkiaSharp;

namespace LingCat_Desktop.Ui;

internal sealed partial class MainWindowView
{
    private Window? _meetingWindow;
    private (string ChatId, string MeetingId)? _meeting;
    private bool _openingMeeting;
    public Task MeetingRelease { get; private set; } = Task.CompletedTask;

    private async Task OpenMeetingAsync(ChatSummary chat)
    {
        if (_lifetime.IsCancellationRequested || _openingMeeting || FindVisualRoot() is not Window owner) return;
        if (_meetingWindow is { } existing) { existing.Activate(); return; }
        try
        {
            // Probe the same native entry point as VideoView before starting a server-side meeting.
            using var bitmap = new SKBitmap();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            Console.Error.WriteLine($"[会议] 无法加载 SkiaSharp：{ex.Message}");
            owner.ShowToast("无法加载会议图形库。请从完整的 publish 目录启动 LingCat，并检查 SkiaSharp 原生库及其依赖。");
            return;
        }
        var title = _auth.Profiles.ChatTitle(chat);
        var client = _auth.Client;
        var accessToken = _auth.Stored.Token;
        var token = _lifetime.Token;
        _openingMeeting = true;
        try
        {
            var active = await MeetingApi.GetActiveMeetingAsync(client, new(accessToken, chat.Id)).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var started = active.HasMeeting ? null : await MeetingApi.StartMeetingAsync(client,
                new(accessToken, chat.Id)).WaitAsync(token).ConfigureAwait(false);
            string meetingId = started?.MeetingId ?? active.MeetingId;
            string starter = started?.StarterUserId ?? active.StarterUserId;
            if (string.IsNullOrWhiteSpace(meetingId)) throw new InvalidOperationException("Missing meeting ID.");
            UiThread.Post(() =>
            {
                _openingMeeting = false;
                if (token.IsCancellationRequested) return;
                var window = new Window { Title = $"会议 · {active.Title ?? title}", Padding = Thickness.Zero };
                window.Resizable(960, 650, 480, 370, 2200, 1600);
                Func<CancellationToken, Task>? end = starter == _auth.Stored.UserId
                    ? ct => MeetingApi.EndMeetingAsync(client, new(accessToken, chat.Id, meetingId)).WaitAsync(ct) : null;
                MeetingRelease = MeetingWindow.Attach(window, [], new DesktopMeetingTokenProvider(client, accessToken, chat.Id, meetingId), end);
                _meetingWindow = window;
                _meeting = (chat.Id, meetingId);
                window.Closed += () => { _meetingWindow = null; _meeting = null; };
                window.Show();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            UiThread.Post(() =>
            {
                _openingMeeting = false;
                if (!token.IsCancellationRequested) owner.ShowToast($"无法打开会议（{ex.GetType().Name}）");
            });
        }
    }

    private void CloseEndedMeeting(string chatId, string meetingId)
    {
        if (_meeting == (chatId, meetingId)) _meetingWindow?.Close();
    }
}
