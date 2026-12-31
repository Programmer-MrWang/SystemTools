namespace SystemTools.ConfigHandlers;

internal static class GlassStyle
{
    public const int Classic = 0;
    public const int Optical = 1;

    // Older builds stored the optional toolbar edge effect as index 2.
    public static int Normalize(int value, bool allowEdge) =>
        value == Optical || (allowEdge && value == 2) ? Optical : Classic;
}
