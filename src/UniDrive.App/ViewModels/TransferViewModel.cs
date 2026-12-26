using UniDrive.App.Infrastructure;
using UniDrive.Engine;

namespace UniDrive.App.ViewModels;

public sealed class TransferViewModel : ObservableObject
{
    private TransferInfo _info;
    private string _account;
    private long _sampleBytes;
    private DateTimeOffset _sampleTime;
    private double _bytesPerSecond;

    public TransferViewModel(TransferInfo info, string account)
    {
        _info = info;
        _account = account;
        _sampleBytes = info.BytesDone;
        _sampleTime = DateTimeOffset.Now;
        var elapsed = (_sampleTime - info.Started).TotalSeconds;
        if (elapsed >= 1) _bytesPerSecond = info.BytesDone / elapsed;
    }

    public Guid Id => _info.Id;
    public string FileName => _info.FileName;

    public string Subtitle =>
        (_info.Direction == TransferDirection.Upload ? "Uploading  ·  " : "Downloading  ·  ") + _account;

    public bool IsUnknownSize => _info.BytesTotal <= 0;

    public double Percent =>
        IsUnknownSize ? 100 : Math.Clamp(_info.BytesDone * 100.0 / _info.BytesTotal, 0, 100);

    public string Progress
    {
        get
        {
            var text = IsUnknownSize
                ? Format.Size(_info.BytesDone)
                : $"{Format.Size(_info.BytesDone)} of {Format.Size(_info.BytesTotal)}";
            return _bytesPerSecond >= 1 ? $"{text}  ·  {Format.Size((long)_bytesPerSecond)}/s" : text;
        }
    }

    public void Update(TransferInfo info, string account)
    {
        if (_info == info && _account == account) return;
        _info = info;
        _account = account;
        Raise(null);
    }

    /// <summary>Measure the speed since the previous tick.</summary>
    public void Tick()
    {
        var now = DateTimeOffset.Now;
        var seconds = (now - _sampleTime).TotalSeconds;
        if (seconds < 0.5) return;
        var current = Math.Max(0, _info.BytesDone - _sampleBytes) / seconds;
        _bytesPerSecond = _bytesPerSecond <= 0 ? current : (_bytesPerSecond + current) / 2;
        _sampleBytes = _info.BytesDone;
        _sampleTime = now;
        Raise(nameof(Progress));
    }
}
