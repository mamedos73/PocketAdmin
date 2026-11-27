namespace PocketAdmin;

[ContentProperty(nameof(Key))]
public sealed class UiExtension : IMarkupExtension<string>
{
    public string Key { get; set; } = "";
    public string ProvideValue(IServiceProvider serviceProvider) => UiText.Get(Key);
    object IMarkupExtension.ProvideValue(IServiceProvider serviceProvider) => ProvideValue(serviceProvider);
}
