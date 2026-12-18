namespace Common.Extensions.NpOn.ICommonDb.DbResults.Blocks;

public sealed class NpOnDataPage : IDisposable
{
    public int RowCount { get; }
    public int ChannelCount { get; }
    public IReadOnlyList<INpOnBlock> Blocks { get; }
    public IReadOnlyDictionary<string, int> NameToIndexMap { get; }
    private int _disposed;

    public NpOnDataPage(int rowCount, IReadOnlyList<INpOnBlock> blocks, IReadOnlyDictionary<string, int> nameToIndexMap)
    {
        RowCount = rowCount;
        Blocks = blocks;
        ChannelCount = blocks.Count;
        NameToIndexMap = nameToIndexMap;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        for (int i = 0; i < Blocks.Count; i++)
        {
            Blocks[i].Dispose();
        }
    }
}

