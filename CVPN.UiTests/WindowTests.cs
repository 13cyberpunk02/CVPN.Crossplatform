using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CVPN.Controls;
using CVPN.Models.Enums;
using CVPN.ViewModels;
using CVPN.Views;

namespace CVPN.UiTests;

/// <summary>
/// Настоящее окно приложения, нарисованное без экрана. Привязки проверяются
/// при сборке, но не всё: шаблоны, стили, привязки к родителю и код окон
/// ломаются только во время работы - это и ловится здесь.
/// </summary>
public class WindowTests
{
    private static (MainWindow Window, MainViewModel Shell) Open(double width = 1000, double height = 680)
    {
        var shell = TestEnvironment.StartTest();
        var window = new MainWindow { DataContext = shell, Width = width, Height = height };
        window.Show();
        Settle();
        return (window, shell);
    }

    /// <summary>Выполнить отложенную работу и прокрутить анимации перехода между страницами.</summary>
    private static void Settle()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(30);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Did not happen: " + what);
            Settle();
            await Task.Delay(10);
        }
    }

    /// <summary>Элемент по x:Name где угодно в окне - поля x:Name из другой сборки не видны.</summary>
    private static T Named<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static void AssertNoProblems() =>
        Assert.True(TestEnvironment.Problems.Items.Count == 0,
            "Problems while rendering:\n" + string.Join("\n", TestEnvironment.Problems.Items) +
            "\nWarnings:\n" + string.Join("\n", TestEnvironment.Problems.Warnings));

    // Ключ пункта меню → разметка страницы
    private static readonly Dictionary<string, Type> Pages = new()
    {
        ["connection"] = typeof(ConnectionView),
        ["profiles"] = typeof(ProfilesView),
        ["routing"] = typeof(RoutingView),
        ["connections"] = typeof(ConnectionsView),
        ["logs"] = typeof(LogsView),
        ["byedpi"] = typeof(ByeDpiView),
        ["settings"] = typeof(SettingsView)
    };

    [AvaloniaTheory]
    [InlineData("dark", 1000)]
    [InlineData("light", 1000)]
    // Ширина телефона: вместо бокового меню - нижняя панель
    [InlineData("dark", 400)]
    public void Every_page_renders_without_binding_errors(string theme, double width)
    {
        var (window, shell) = Open(width, 760);
        shell.Settings.Theme = theme;

        Assert.Equal(Pages.Keys.Order(), shell.NavItems.Select(n => n.Key).Order());

        foreach (var item in shell.NavItems)
        {
            shell.SelectedNav = item;
            Settle();

            var view = window.GetVisualDescendants().FirstOrDefault(v => v.GetType() == Pages[item.Key]);
            Assert.True(view is not null, $"page '{item.Key}' is not on screen");
            Assert.NotNull(window.CaptureRenderedFrame());
        }

        AssertNoProblems();
    }

    [AvaloniaFact]
    public void Row_buttons_get_their_page_commands()
    {
        // Внутри шаблона строки контекст - профиль или пресет, а команды страницы
        // берутся у #Root. Пока страница собирается, привязка видит пустой
        // DataContext и предупреждает; здесь проверяем, что в итоге команды на месте
        var (window, shell) = Open();

        shell.SelectedNav = shell.NavItems.Single(n => n.Key == "profiles");
        Settle();
        var rows = window.GetVisualDescendants().OfType<StackPanel>().Where(p => p.Classes.Contains("actions")).ToList();
        Assert.Equal(shell.Profiles.Count, rows.Count);
        foreach (var row in rows)
        {
            var commands = row.Children.OfType<Button>().Select(b => b.Command).ToList();
            Assert.Equal(
                [shell.ProfilesPage.ExportProfile, shell.ProfilesPage.EditProfileCommand, shell.ProfilesPage.RemoveProfile],
                commands);
        }

        shell.SelectedNav = shell.NavItems.Single(n => n.Key == "routing");
        Settle();
        var presets = window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("preset")).ToList();
        Assert.NotEmpty(presets);
        Assert.All(presets, b => Assert.Same(shell.RoutingPage.ApplyPreset, b.Command));
    }

    [AvaloniaFact]
    public void Opening_settings_does_not_touch_language_or_theme()
    {
        // Выпадающие списки, пока собираются, отдавали null: язык становился «системным»
        // и приложение предлагало перезапуститься при каждом открытии настроек
        var (_, shell) = Open();
        var touched = new List<string?>();
        shell.Settings.PropertyChanged += (_, e) => touched.Add(e.PropertyName);

        shell.SelectedNav = shell.NavItems.Single(n => n.Key == "settings");
        Settle();

        Assert.DoesNotContain(nameof(shell.Settings.Language), touched);
        Assert.DoesNotContain(nameof(shell.Settings.Theme), touched);
        Assert.Equal("en", shell.Settings.Language);
        Assert.Equal("dark", shell.Settings.Theme);
    }

    [AvaloniaFact]
    public void Phone_width_swaps_the_sidebar_for_the_bottom_bar()
    {
        var (wide, _) = Open(1000);
        Assert.True(Named<Border>(wide, "Sidebar").IsVisible);
        Assert.False(Named<Border>(wide, "BottomBar").IsVisible);
        wide.Close();

        var (narrow, _) = Open(400);
        Assert.False(Named<Border>(narrow, "Sidebar").IsVisible);
        Assert.True(Named<Border>(narrow, "BottomBar").IsVisible);
    }

    [AvaloniaFact]
    public async Task Clicking_the_dial_connects_and_clicking_again_disconnects()
    {
        var (window, shell) = Open();
        var core = window.GetVisualDescendants().OfType<ConnectDial>().Single()
            .GetVisualDescendants().OfType<Button>().Single(b => b.Name == "Core");

        void Click()
        {
            // Настоящий щелчок мышью по центру круга - через всю цепочку ввода
            var center = core.TranslatePoint(new Point(core.Bounds.Width / 2, core.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
        }

        Click();
        await Until(() => shell.State == TunnelState.Connected, "connected after a click");

        Assert.Single(TestEnvironment.Backends.Created);
        Assert.Contains(shell.Log, e => e.Raw.Contains("dial clicked", StringComparison.Ordinal));

        Click();
        await Until(() => shell.State == TunnelState.Disconnected, "disconnected after the second click");

        AssertNoProblems();
    }

    [AvaloniaFact]
    public void Theme_button_switches_the_theme()
    {
        var (window, shell) = Open();
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ThemeButton");
        Assert.Equal(ThemeVariant.Dark, Application.Current!.ActualThemeVariant);

        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Settle();

        Assert.Equal("light", shell.Settings.Theme);
        Assert.Equal(ThemeVariant.Light, Application.Current.ActualThemeVariant);
        AssertNoProblems();
    }
}
