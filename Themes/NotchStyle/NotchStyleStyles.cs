using Avalonia.Styling;
using System;
using System.Reflection;

namespace SystemTools.Themes.NotchStyle;

public sealed class NotchStyleStyles : Styles
{
    private static readonly Uri ThemeResourceUri =
        new("avares://SystemTools/Themes/NotchStyle/Theme.axaml.txt");

    public NotchStyleStyles()
    {
        Add(RuntimeThemeXamlLoader.LoadStyles(ThemeResourceUri, Assembly.GetExecutingAssembly(), "Notch Style"));
    }
}
