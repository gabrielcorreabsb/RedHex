using System.Windows.Markup;
using RedHexLauncher.Services;

namespace RedHexLauncher;

/// <summary>
/// Resolves localized UI strings from <see cref="Strings"/> directly in XAML via <c>{local:Loc Key}</c>.
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension() { }

    public LocExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        string.IsNullOrWhiteSpace(Key) ? "" : Strings.Get(Key);
}
