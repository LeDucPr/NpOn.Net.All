using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.ICommonDb.DbResults;

namespace NpOn.Core.Infras.Tests.Infrastructure;

public class MockRowWrapper : INpOnRowWrapper
{
    private readonly Dictionary<string, INpOnCell> _cells;

    public MockRowWrapper(Dictionary<string, INpOnCell> cells)
    {
        _cells = cells;
    }

    public IReadOnlyDictionary<string, INpOnCell> GetRowWrapper() => _cells;
}

public class MockVectorTableWrapper : INpOnTableWrapper, INpOnWrapperResult
{
    public IReadOnlyList<Common.Extensions.NpOn.ICommonDb.DbResults.Blocks.NpOnDataPage>? Pages { get; }
    public IReadOnlyDictionary<string, int>? NameToIndexMap { get; }
    public IReadOnlyDictionary<int, INpOnRowWrapper?> RowWrappers => new Dictionary<int, INpOnRowWrapper?>();
    public INpOnCollectionWrapper CollectionWrappers => throw new NotImplementedException();
    public bool Status { get; set; } = true;
    public long QueryTimeMilliseconds { get; set; } = 1;

    public MockVectorTableWrapper(
        IReadOnlyList<Common.Extensions.NpOn.ICommonDb.DbResults.Blocks.NpOnDataPage> pages,
        IReadOnlyDictionary<string, int> nameToIndexMap)
    {
        Pages = pages;
        NameToIndexMap = nameToIndexMap;
    }

    public void Dispose() { }
    public void SetSuccess() => Status = true;
    public INpOnWrapperResult SetFail(EDbError error) { Status = false; return this; }
    public INpOnWrapperResult SetFail(string errorString) { Status = false; return this; }
    public INpOnWrapperResult SetFail(Exception ex) { Status = false; return this; }
}

public class MockTableWrapper : INpOnSuperTableWrapper
{
    private readonly List<INpOnRowWrapper> _rows;
    public bool Status { get; set; } = true;
    public long QueryTimeMilliseconds { get; set; } = 1;

    public MockTableWrapper(List<INpOnRowWrapper> rows)
    {
        _rows = rows;
    }

    public IReadOnlyDictionary<int, INpOnRowWrapper?> RowWrappers =>
        _rows.Select((r, i) => new KeyValuePair<int, INpOnRowWrapper?>(i, r))
             .ToDictionary(k => k.Key, v => v.Value);

    public INpOnCollectionWrapper CollectionWrappers => throw new NotImplementedException();

    public void Dispose() { }
    public void SetSuccess() => Status = true;
    public INpOnWrapperResult SetFail(EDbError error) { Status = false; return this; }
    public INpOnWrapperResult SetFail(string errorString) { Status = false; return this; }
    public INpOnWrapperResult SetFail(Exception ex) { Status = false; return this; }
}
