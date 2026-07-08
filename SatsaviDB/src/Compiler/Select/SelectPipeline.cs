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
        bool caseSensitiveLike)
    {
        if (PhysicalPlanCompiler.TryCompile(select, builder, schema, pool, caseSensitiveLike))
            return;

        if (select.Prior != null)
        {
            CompoundSelectCompiler.Compile(select, builder, schema);
            return;
        }

        SelectCompiler.CompileLegacySelect(select, builder, schema, pool, caseSensitiveLike);
    }
}
