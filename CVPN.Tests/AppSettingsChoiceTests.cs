using CVPN.Services;

namespace CVPN.Tests;

/// <summary>
/// Выпадающий список языка и темы, пока собирается и ещё не нашёл пункт,
/// записывает в настройку null. Раньше это превращалось в «» - язык системы:
/// при каждом открытии настроек приложение предлагало перезапуститься, а тема
/// на мгновение переключалась на системную.
/// </summary>
public class AppSettingsChoiceTests
{
    [Theory]
    [InlineData(nameof(AppSettings.Language), "ru")]
    [InlineData(nameof(AppSettings.Theme), "dark")]
    public void Null_from_a_combo_box_is_not_a_choice(string property, string chosen)
    {
        var settings = new AppSettings();
        var prop = typeof(AppSettings).GetProperty(property)!;
        prop.SetValue(settings, chosen);

        var changed = false;
        settings.PropertyChanged += (_, e) => changed |= e.PropertyName == property;

        prop.SetValue(settings, null);

        Assert.Equal(chosen, prop.GetValue(settings));
        Assert.False(changed);
    }

    [Fact]
    public void System_option_is_still_selectable()
    {
        // «Системный» - это пустая строка, а не null: такой выбор сохраняется
        var settings = new AppSettings { Language = "ru", Theme = "dark" };

        settings.Language = "";
        settings.Theme = "";

        Assert.Equal("", settings.Language);
        Assert.Equal("", settings.Theme);
    }
}
