using System.Buffers;
using System.Diagnostics;
using Common.Extensions.NpOn.CommonEnums.DatabaseEnums;
using Common.Extensions.NpOn.CommonMode;

namespace Common.Extensions.NpOn.ICommonDb.DbResults;

public interface INpOnWrapperResult : IDisposable // for pooling
{
    void SetSuccess();
    INpOnWrapperResult SetFail(EDbError error);
    INpOnWrapperResult SetFail(string errorString);
    INpOnWrapperResult SetFail(Exception ex);
    long QueryTimeMilliseconds { get; }
    bool Status { get; }
    string? ErrorMessage => null;
    Exception? LastException => null;
}

public interface INpOnWrapperResult<out TParent, out TChild> : INpOnWrapperResult where TParent : class
{
    TParent Parent { get; }
    TChild Result { get; }
}

public class NpOnWrapperResult : INpOnWrapperResult
{
    private bool _isSuccess = false;
    private string? _errorString = null;
    private Exception? _lastException = null;

    // Stopwatch 
    private readonly Stopwatch _stopwatch;
    private long _queryTimeMilliseconds = 0;
    private bool _isStopped = false;

    // Optional rented flat-buffer backing for DynamicObjectMapper / zero-alloc tabular tests
    private object?[]? _flatData;
    private readonly int _flatColumnCount;
    private readonly int _flatRowCount;
    private readonly IReadOnlyList<string>? _flatColumnNames;

    public NpOnWrapperResult()
    {
        _stopwatch = Stopwatch.StartNew();
    }

    public NpOnWrapperResult(IReadOnlyList<string> columnNames, int rowCount, object?[] rentedFlatBuffer)
    {
        ArgumentNullException.ThrowIfNull(columnNames);
        ArgumentNullException.ThrowIfNull(rentedFlatBuffer);
        _stopwatch = Stopwatch.StartNew();
        _flatColumnNames = columnNames;
        _flatColumnCount = columnNames.Count;
        _flatRowCount = rowCount;
        _flatData = rentedFlatBuffer;
        SetSuccess();
    }

    public object? GetFlatValue(int rowIndex, int columnIndex)
    {
        if (_flatData is null)
            throw new ObjectDisposedException(nameof(NpOnWrapperResult));
        if ((uint)rowIndex >= (uint)_flatRowCount || (uint)columnIndex >= (uint)_flatColumnCount)
            throw new ArgumentOutOfRangeException(nameof(rowIndex));

        return _flatData[(rowIndex * _flatColumnCount) + columnIndex];
    }

    private void SetStopExecute()
    {
        if (_isStopped)
            return;
        _stopwatch.Stop();
        _queryTimeMilliseconds = _stopwatch.ElapsedMilliseconds;
        _isStopped = !_isStopped;
    }

    public void SetSuccess()
    {
        _errorString = null;
        _lastException = null;
        _isSuccess = true;
        SetStopExecute();
    }

    public INpOnWrapperResult SetFail(EDbError error)
    {
        _errorString = error.GetDisplayName();
        _lastException = null;
        _isSuccess = false;
        SetStopExecute();
        return this;
    }

    public INpOnWrapperResult SetFail(Exception ex)
    {
        _errorString = ex.Message;
        _lastException = ex;
        _isSuccess = false;
        SetStopExecute();
        return this;
    }

    public INpOnWrapperResult SetFail(string errorString)
    {
        _errorString = errorString;
        _lastException = null;
        _isSuccess = false;
        SetStopExecute();
        return this;
    }

    public long QueryTimeMilliseconds => _queryTimeMilliseconds;

    public bool Status => _isSuccess;

    public string? ErrorMessage => _errorString;

    public Exception? LastException => _lastException;

    public virtual void Dispose()
    {
        object?[]? buffer = Interlocked.Exchange(ref _flatData, null);
        if (buffer is not null)
        {
            ArrayPool<object?>.Shared.Return(buffer, clearArray: true);
        }
    }
}

/// <summary>
/// Wrapper class receiving the query parent object and lazily producing the mapped result.
/// </summary>
public abstract class NpOnWrapperResult<TParent, TChild>
    : NpOnWrapperResult, INpOnWrapperResult<TParent, TChild> where TParent : class
{
    public TParent Parent { get; }
    private readonly Lazy<TChild> _lazyResult;
    public TChild Result => _lazyResult.Value;

    protected NpOnWrapperResult(TParent parent) : base()
    {
        Parent = parent;
        _lazyResult = new Lazy<TChild>(CreateResult);
    }

    protected abstract TChild CreateResult();
}
