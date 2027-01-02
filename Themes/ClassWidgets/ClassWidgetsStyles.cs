using Avalonia.Controls.Templates;
using Avalonia.Styling;
using System;
using System.Linq;

namespace SystemTools.Themes.ClassWidgets;

public sealed class ClassWidgetsStyles : Styles
{
    private static readonly Uri ThemeResourceUri =
        new("avares://SystemTools/Themes/ClassWidgets/Theme.axaml.txt");

    public ClassWidgetsStyles()
    {
        var classIslandAssembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly =>
                string.Equals(assembly.GetName().Name, "ClassIsland", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("ClassIsland host assembly is not loaded.");

        var styles = RuntimeThemeXamlLoader.LoadStyles(ThemeResourceUri, classIslandAssembly, "ClassWidgets");

        var cardTemplate = new FuncDataTemplate<object?>((_, _) => new ClassWidgetsCard());
        Resources["ClassWidgets.CardTemplate"] = cardTemplate;
        styles.Resources["ClassWidgets.CardTemplate"] = cardTemplate;

        Add(styles);
    }
}
