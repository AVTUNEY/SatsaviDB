using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed class RetainedHashTable
{
    internal RetainedHashTable(HashJoinTable table, Pager pager, uint rootPage, long contentVersion)
    {
        Table = table;
        Pager = pager;
        RootPage = rootPage;
        ContentVersion = contentVersion;
    }

    internal HashJoinTable Table { get; }
    internal Pager Pager { get; }
    internal uint RootPage { get; }
    internal long ContentVersion { get; }
    internal bool Complete { get; set; }

    internal bool Matches(Pager pager, uint rootPage)
        => Complete && ReferenceEquals(Pager, pager) && RootPage == rootPage && Pager.ContentVersion == ContentVersion;
}
