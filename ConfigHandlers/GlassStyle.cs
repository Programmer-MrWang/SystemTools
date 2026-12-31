namespace SystemTools.ConfigHandlers;

// Persisted ComboBox indices. Keep the original 0/1 selections.
internal static class GlassStyle
{
    public const int Classic = 0;
    public const int Lightweight = 1;
    public const int Edge = 2; // Only the small floating toolbar can opt into edge capture.

    public static int Normalize(int value, bool allowEdge) =>
        value is Classic or Lightweight || (allowEdge && value == Edge) ? value : Classic;
}
