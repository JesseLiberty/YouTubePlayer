using System.Reflection;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Google.Apis.Http;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using YouTubePlayer;
using YouTubePlayer.Services;

internal static class SyncColorVerification
{
    public static void Run()
    {
        var window = new MainWindow();
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new YouTubeService(new BaseClientService.Initializer
        {
            HttpClientFactory = new BlockingHttpFactory(requestStarted)
        });
        var client = (YouTubeClient)Field("_client").GetValue(window)!;
        typeof(YouTubeClient).GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(client, service);
        var lifetime = (CancellationTokenSource)Field("_lifetime").GetValue(window)!;
        try
        {
            window.Show();
            window.UpdateLayout();
            var button = (Button)window.FindName("SyncButton");
            var idle = (SolidColorBrush)button.Background;
            Require(idle.Color == Color.FromRgb(0x4C, 0xAF, 0x50), "Sync did not start green.");

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var sync = (Task)Field("_syncTask").GetValue(window)!;
            Require(!sync.IsCompleted && !button.IsEnabled && ColorOf(button) == Colors.Red,
                "Click did not immediately start sync and turn the button red.");
            PumpUntil(() => requestStarted.Task.IsCompleted, TimeSpan.FromSeconds(5));
            var deadline = DateTime.UtcNow.AddMilliseconds(1300);
            PumpUntil(() =>
            {
                Require(!sync.IsCompleted && ColorOf(button) == Colors.Red,
                    "The button did not remain red while sync was pending.");
                return DateTime.UtcNow >= deadline;
            }, TimeSpan.FromSeconds(5));
            Require(Descendants<Border>(button).Any(border =>
                    border.Background is SolidColorBrush brush && brush.Color == Colors.Red),
                "The disabled button did not visibly remain red.");

            lifetime.Cancel();
            PumpUntil(() => sync.IsCompleted, TimeSpan.FromSeconds(5));
            sync.GetAwaiter().GetResult();
            Require(button.IsEnabled && ReferenceEquals(button.Background, idle),
                "Sync did not restore the green button after cancellation completed.");
            Console.WriteLine("PASS: Sync stays red throughout a pending request and returns to green after cancellation.");
        }
        finally
        {
            lifetime.Cancel();
            window.Close();
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private static FieldInfo Field(string name) =>
        typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static Color ColorOf(Button button) => ((SolidColorBrush)button.Background).Color;

    private static void PumpUntil(Func<bool> done, TimeSpan timeout)
    {
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow + timeout;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            if (done() || DateTime.UtcNow >= deadline)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        Require(done(), "Timed out waiting for sync verification.");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class BlockingHttpFactory(TaskCompletionSource started) : Google.Apis.Http.IHttpClientFactory
    {
        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args) =>
            new(new ConfigurableMessageHandler(new BlockingHandler(started)));
    }

    private sealed class BlockingHandler(TaskCompletionSource started) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The blocked request unexpectedly completed.");
        }
    }
}
