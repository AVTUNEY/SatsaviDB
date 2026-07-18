using System;
using System.Collections.Generic;

namespace SatsaviDB.Infrastructure.Memory;


internal static class ComparerCache
{



    public static readonly StringComparer OrdinalIgnoreCase = StringComparer.OrdinalIgnoreCase;




    public static readonly StringComparer Ordinal = StringComparer.Ordinal;




    public static readonly StringComparer CurrentCultureIgnoreCase = StringComparer.CurrentCultureIgnoreCase;
}

