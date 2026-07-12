namespace SatsaviDB.Compiler;

public sealed class SelectPipelineOptions
{
    public static readonly SelectPipelineOptions Default = new();

    public bool DisableLegacySelectFallback { get; init; }
    public Action<string>? OnLegacySelectFallback { get; init; }
}
