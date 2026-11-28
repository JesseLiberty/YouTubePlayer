using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Reflection;
using YouTubePlayer;
using YouTubePlayer.Models;

internal static class CollapseVerification
{
    public static void Run(MainWindow window, SeriesColumn[] columns)
    {
        var first = columns[0].Videos[0];
        var second = new VideoItem { VideoId = "collapse-test-2", Title = "Second title", Description = "Second description" };
        columns[1].Videos.Add(second);
        window.UpdateLayout();

        var toggle = (Button)window.FindName("CollapseButton");
        var color = ((SolidColorBrush)toggle.Background).Color;
        Require(color == Color.FromRgb(0x4C, 0xAF, 0x50), "Collapse button is not green.");
        Require((string)toggle.Content == "Collapse" && !window.AreCardsCollapsed, "Cards should start expanded.");
        var firstCard = Card(window, first);
        var secondCard = Card(window, second);
        var firstTitle = Title(firstCard, first);
        var secondTitle = Title(secondCard, second);
        var description = Descendants<TextBlock>(secondCard).Single(text => text.Text == second.Description);
        Require(description.IsVisible, "Expanded card description is not visible.");

        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.UpdateLayout();
        Require(window.AreCardsCollapsed && (string)toggle.Content == "Expand", "Collapse did not toggle the label.");
        Require(((SolidColorBrush)toggle.Background).Color == color &&
                Descendants<Border>(toggle).Any(border => border.Background is SolidColorBrush brush && brush.Color == color),
            "Collapse changed the button color.");
        Require(firstTitle.IsVisible && secondTitle.IsVisible && !description.IsVisible,
            "Collapse did not hide details while retaining every title.");
        Require(ReferenceEquals(firstCard, Card(window, first)) && ReferenceEquals(secondCard, Card(window, second)),
            "Collapse replaced the existing interactive cards.");

        var newVideo = new VideoItem { VideoId = "collapse-test-3", Title = "New title", Description = "New description" };
        columns[1].Videos.Add(newVideo);
        window.UpdateLayout();
        var newCard = Card(window, newVideo);
        Require(Title(newCard, newVideo).IsVisible &&
                !Descendants<TextBlock>(newCard).Single(text => text.Text == newVideo.Description).IsVisible,
            "A card added while collapsed was not collapsed.");

        var details = (FrameworkElement)window.FindName("DetailsPane");
        firstCard.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, firstTitle));
        Require(ReferenceEquals(details.DataContext, first), "Collapsed card click did not select its details.");

        var remove = Descendants<Button>(firstCard).Single(button => button.ToolTip as string == "Remove from list");
        Require(remove.IsVisible && remove.IsEnabled, "Collapsed card's remove button is not available.");
        var removeClick = new RoutedEventArgs(Button.ClickEvent);
        remove.RaiseEvent(removeClick);
        Require(removeClick.Handled && ReferenceEquals(details.DataContext, first),
            "Remove click bubbled to the card or selected another video.");

        var removeDoubleClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Control.MouseDoubleClickEvent,
            Source = remove
        };
        firstCard.RaiseEvent(removeDoubleClick);
        Require(!removeDoubleClick.Handled && !window.OwnedWindows.OfType<PlayerWindow>().Any(),
            "Double-clicking remove opened the video.");

        first.PositionSeconds = 42;
        var opened = false;
        window.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            var player = window.OwnedWindows.OfType<PlayerWindow>().Single();
            opened = player.Title == first.Title &&
                (int)typeof(PlayerWindow).GetField("_startPositionSeconds", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(player)! == 42;
            player.Close();
        }));
        var doubleClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Control.MouseDoubleClickEvent,
            Source = firstTitle
        };
        firstCard.RaiseEvent(doubleClick);
        Require(opened && doubleClick.Handled, "Collapsed title double-click did not open the video.");

        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.UpdateLayout();
        Require(!window.AreCardsCollapsed && (string)toggle.Content == "Collapse" && description.IsVisible,
            "Expand did not restore the full card.");
        Require(((SolidColorBrush)toggle.Background).Color == color &&
                Descendants<Border>(toggle).Any(border => border.Background is SolidColorBrush brush && brush.Color == color),
            "Toggle button did not remain green.");
        Console.WriteLine("PASS: collapse and expand preserve card actions, remove button, newly added cards, and green button.");
    }

    private static Button Card(MainWindow window, VideoItem video) =>
        Descendants<Button>(window).Single(button => ReferenceEquals(button.Tag, video) &&
            button.ToolTip as string == "Drag to reorder within this column");

    private static TextBlock Title(Button card, VideoItem video) =>
        Descendants<TextBlock>(card).Single(text => text.Text == video.Title);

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
}
