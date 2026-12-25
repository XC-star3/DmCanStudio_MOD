using System.Globalization;
using DmCanStudio.Contracts;

namespace HighTorqueMotorPlugin.Services;

public enum PluginLanguage
{
    Auto,
    Chinese,
    English
}

/// <summary>
/// Exception carrying localized English and Chinese user-facing messages.
/// </summary>
public sealed class LocalizedPluginException : Exception
{
    public LocalizedPluginException(string english, string chinese, Exception? inner = null)
        : base(english, inner)
    {
        LocalizedMessage = new PanelText(english, chinese);
    }

    public LocalizedPluginException(PanelText message, Exception? inner = null)
        : base(message.English, inner)
    {
        LocalizedMessage = message;
    }

    public PanelText LocalizedMessage { get; }
}

public static class PluginText
{
    public static bool IsChinese(PluginLanguage language) => language switch
    {
        PluginLanguage.Chinese => true,
        PluginLanguage.English => false,
        _ => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
    };

    public static string Pick(string english, string chinese, PluginLanguage language) =>
        IsChinese(language) ? chinese : english;

    public static string Resolve(PanelText text, PluginLanguage language) =>
        IsChinese(language)
            ? (string.IsNullOrEmpty(text.Chinese) ? text.English : text.Chinese)
            : text.English;

    public static PanelText FromException(Exception ex)
    {
        if (ex is LocalizedPluginException lpe)
            return lpe.LocalizedMessage;

        if (ex is TimeoutException)
            return new PanelText(ex.Message, $"通信超时：{ex.Message}");

        if (ex is UnauthorizedAccessException)
            return new PanelText($"Port access denied: {ex.Message}", $"串口访问被拒绝（可能已被其他程序占用）：{ex.Message}");

        if (ex is IOException)
            return new PanelText($"I/O error: {ex.Message}", $"串口读写错误：{ex.Message}");

        return new PanelText(ex.Message, ex.Message);
    }
}
