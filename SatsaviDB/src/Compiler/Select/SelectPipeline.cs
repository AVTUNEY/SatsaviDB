using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

internal static class SelectPipeline
{
    public static void Compile(
        Select select,
        VdbeBuilder builder,
        DatabaseSchema schema,
        StringInterningPool? pool,
        bool caseSensitiveLike,
        SelectPipelineOptions? options = null)
    {
        options ??= SelectPipelineOptions.Default;

        if (PhysicalPlanCompiler.TryCompile(select, builder, schema, pool, caseSensitiveLike, out var rejectionReason))
            return;

        if (select.Prior != null)
        {
            RecordFallback(options, "compound SELECT requires CompoundSelectCompiler");
            CompoundSelectCompiler.Compile(select, builder, schema);
            return;
        }

        RecordFallback(options, rejectionReason ?? "physical-plan compiler declined SELECT; legacy SelectCompiler required");
        SelectCompiler.CompileLegacySelect(select, builder, schema, pool, caseSensitiveLike);
    }

    private static void RecordFallback(SelectPipelineOptions options, string reason)
    {
        options.OnLegacySelectFallback?.Invoke(reason);
        if (options.DisableLegacySelectFallback)
            throw new SatsaviException($"Legacy SELECT fallback disabled: {reason}");
    }
}
