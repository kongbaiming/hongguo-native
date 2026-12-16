namespace HongguoClient.ViewModels;

/// <summary>左侧导航项。图标用 Segoe Fluent Icons 的码位，窄窗时只显示图标。</summary>
public sealed class NavigationItem
{
    public NavigationItem(string key, string label, string glyph, int badge = 0)
    {
        Key = key;
        Label = label;
        Glyph = glyph;
        Badge = badge;
    }

    public string Key { get; }

    public string Label { get; }

    public string Glyph { get; }

    public int Badge { get; }
}
