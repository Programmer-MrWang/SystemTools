using Avalonia.Styling;
using System;
using System.Linq;

namespace SystemTools.Themes.CardTypeComponent;

public sealed class CardTypeComponentStyles : Styles
{
    private static readonly Uri ThemeResourceUri =
        new("avares://SystemTools/Themes/CardTypeComponent/Theme.axaml.txt");

    public CardTypeComponentStyles()
    {
        var classIslandAssembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly =>
                string.Equals(assembly.GetName().Name, "ClassIsland", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("ClassIsland host assembly is not loaded.");

        Add(RuntimeThemeXamlLoader.LoadStyles(ThemeResourceUri, classIslandAssembly, "card-type component"));
    }
}
