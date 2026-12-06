namespace DynamicPlugin;

public static class PluginEntry
{
    public static string Greet(int x)
    {
        return $"DynamicPlugin loaded via ALC! 2 * {x} = {x * 2}";
    }
}
