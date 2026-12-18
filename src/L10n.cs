using System;
using System.Globalization;

namespace DualFusion;

public enum AppLanguage
{
    System = 0,
    ZhCn = 1,
    EnUs = 2
}

public static class L
{
    static AppLanguage current = AppLanguage.System;
    static bool isEnglish = ResolveSystemEnglish();

    public static AppLanguage Current => current;
    public static bool IsEnglish => isEnglish;

    public static bool ResolveSystemEnglish() =>
        !CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static void Set(AppLanguage language)
    {
        current = Enum.IsDefined(language) ? language : AppLanguage.System;
        isEnglish = current switch
        {
            AppLanguage.EnUs => true,
            AppLanguage.ZhCn => false,
            _ => ResolveSystemEnglish()
        };
    }

    public static string T(string zh, string en) => isEnglish ? en : zh;

    public static string F(string zhFmt, string enFmt, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, isEnglish ? enFmt : zhFmt, args);

    public static string[] LanguageLabels => [T("跟随系统", "Follow system"), "简体中文", "English"];

    public static string ProfileName(string name) =>
        name == "默认" ? T("默认", "Default") : name;
}
