using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VideoShelf;

/// <summary>アプリ内のプレーヤーで動画を再生する仕組み（Windows の再生機能 / ffmpeg で読む）。</summary>
public interface IVideoBackend : IDisposable
{
    /// <summary>映像を出す部品（プレーヤーの画面に置く）。</summary>
    FrameworkElement View { get; }
    TimeSpan Position { get; }
    /// <summary>長さ（分からなければ 0）。</summary>
    TimeSpan Duration { get; }
    bool IsPlaying { get; }
    double Volume { get; set; }
    bool Muted { get; set; }
    /// <summary>開けた（長さが分かり、再生を始められる）。</summary>
    event Action? Opened;
    /// <summary>最後まで再生した。</summary>
    event Action? Ended;
    /// <summary>開けなかった・途中で読めなくなった（理由）。</summary>
    event Action<string>? Failed;
    void Open(string path, TimeSpan start, bool play);
    void Play();
    void Pause();
    void Seek(TimeSpan position);
}

// =====================================================================================
//  Windows の再生機能（MP4・MKV・WMV・AVI など）
// =====================================================================================

public sealed class MediaElementBackend : IVideoBackend
{
    readonly MediaElement _me = new()
    {
        LoadedBehavior = MediaState.Manual,
        UnloadedBehavior = MediaState.Close,
        ScrubbingEnabled = true,   // 一時停止中にシークしても絵が変わる
        Stretch = Stretch.Uniform,
    };
    TimeSpan _start;
    bool _playOnOpen, _opened, _disposed;
    TimeSpan _holdFrom;
    DateTime _holdUntil;

    public FrameworkElement View => _me;
    public bool IsPlaying { get; private set; }
    public event Action? Opened;
    public event Action? Ended;
    public event Action<string>? Failed;

    public MediaElementBackend()
    {
        RenderOptions.SetBitmapScalingMode(_me, BitmapScalingMode.HighQuality);
        _me.MediaOpened += (_, _) =>
        {
            if (_disposed) return;
            // 開けても映像が出ない（映像のコーデックが Windows に無い）→ ffmpeg で読み直してもらう
            if (!_me.HasVideo) { Failed?.Invoke(Loc.T("この動画の映像は Windows では再生できません")); return; }
            _opened = true;
            // 開いた直後は、再生を始めてから位置を変えないと効かない（止めたまま変えても先頭から始まる）
            _me.Play();
            if (_start > TimeSpan.Zero) { _me.Position = _start; Hold(_start); }
            if (_playOnOpen) IsPlaying = true; else _me.Pause();
            Opened?.Invoke();
        };
        _me.MediaEnded += (_, _) => { if (_disposed) return; IsPlaying = false; _me.Pause(); Ended?.Invoke(); };
        _me.MediaFailed += (_, e) => { if (!_disposed) Failed?.Invoke(e.ErrorException?.Message ?? Loc.T("再生できませんでした")); };
    }

    public TimeSpan Position
    {
        get
        {
            var pos = _me.Position;
            // 再開・シークの直後に一瞬 0 などを返すことがあるので、少しの間は指定した位置より前の値を使わない
            if (_holdUntil > DateTime.UtcNow && pos < _holdFrom) return _holdFrom;
            return pos;
        }
    }

    void Hold(TimeSpan at)
    {
        _holdFrom = at;
        _holdUntil = DateTime.UtcNow.AddMilliseconds(600);
    }

    public TimeSpan Duration => _me.NaturalDuration.HasTimeSpan ? _me.NaturalDuration.TimeSpan : TimeSpan.Zero;
    public double Volume { get => _me.Volume; set => _me.Volume = Math.Clamp(value, 0, 1); }
    public bool Muted { get => _me.IsMuted; set => _me.IsMuted = value; }

    public void Open(string path, TimeSpan start, bool play)
    {
        _start = start;
        _playOnOpen = play;
        _me.Source = new Uri(path);
        _me.Pause(); // 開く（再生は開けてから）
    }

    public void Play()
    {
        if (!_opened || _disposed) return;
        Hold(_me.Position);
        _me.Play();
        IsPlaying = true;
    }

    public void Pause()
    {
        if (!_opened || _disposed) return;
        _me.Pause();
        IsPlaying = false;
    }

    public void Seek(TimeSpan position)
    {
        if (!_opened || _disposed) return;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (Duration > TimeSpan.Zero && position > Duration) position = Duration;
        _me.Position = position;
        _holdFrom = position;
        _holdUntil = DateTime.UtcNow.AddMilliseconds(600);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _me.Stop(); _me.Close(); } catch { }
    }
}

// =====================================================================================
//  ffmpeg で読む（FLV・WebM・Xvid など Windows で再生できない形式）
//  映像は BGRA の生データ、音声は 48kHz ステレオの PCM をそれぞれ ffmpeg から受け取り、音声の進みに映像を合わせる。
//  シークは ffmpeg をその位置から起動し直す。
// =====================================================================================

public sealed class FfmpegBackend : IVideoBackend
{
    const int Rate = 48000;
    const int BytesPerSecond = Rate * 4; // 16bit ステレオ

    readonly string _ffmpeg;
    readonly Image _image = new() { Stretch = Stretch.Uniform };
    WriteableBitmap? _bitmap;
    string _path = "";
    int _w, _h;
    double _fps = 30;
    bool _hasAudio;
    TimeSpan _duration;
    Session? _session;
    bool _playing, _disposed, _endedRaised, _hooked;
    TimeSpan _lastPosition;
    double _volume = 1;
    bool _muted;

    public FfmpegBackend(string ffmpeg)
    {
        _ffmpeg = ffmpeg;
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
    }

    public FrameworkElement View => _image;
    public bool IsPlaying => _playing;
    public TimeSpan Duration => _duration;
    public event Action? Opened;
    public event Action? Ended;
    public event Action<string>? Failed;

    public double Volume { get => _volume; set => _volume = Math.Clamp(value, 0, 1); }
    public bool Muted { get => _muted; set => _muted = value; }
    /// <summary>音声の出力先が無くて、音なしで再生しているか。</summary>
    public bool NoAudioDevice { get; private set; }

    public TimeSpan Position
    {
        get
        {
            if (_session is { } s) _lastPosition = s.Position;
            return _duration > TimeSpan.Zero && _lastPosition > _duration ? _duration : _lastPosition;
        }
    }

    public async void Open(string path, TimeSpan start, bool play)
    {
        _path = path;
        var info = await Task.Run(() => Probe(_ffmpeg, path));
        if (_disposed) return;
        if (info == null) { Failed?.Invoke(Loc.T("ffmpeg でも読めませんでした")); return; }
        (_w, _h, _fps, _hasAudio, _duration) = info.Value;
        _bitmap = new WriteableBitmap(_w, _h, 96, 96, PixelFormats.Bgra32, null);
        _image.Source = _bitmap;
        _playing = play;
        StartSession(start < _duration || _duration == TimeSpan.Zero ? start : TimeSpan.Zero);
        if (!_hooked) { CompositionTarget.Rendering += OnRendering; _hooked = true; }
        Opened?.Invoke();
    }

    public void Play()
    {
        if (_session == null || _disposed) return;
        if (_endedRaised) { _endedRaised = false; StartSession(TimeSpan.Zero); }
        _playing = true;
        _session.Resume();
    }

    public void Pause()
    {
        if (_session == null || _disposed) return;
        _playing = false;
        _session.Pause();
    }

    public void Seek(TimeSpan position)
    {
        if (_session == null || _disposed) return;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (_duration > TimeSpan.Zero && position >= _duration) position = _duration - TimeSpan.FromSeconds(0.5);
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        _endedRaised = false;
        StartSession(position);
    }

    void StartSession(TimeSpan start)
    {
        _session?.Dispose();
        _lastPosition = start;
        _session = new Session(this, start);
        if (_session.NoAudioDevice) NoAudioDevice = true;
    }

    /// <summary>画面を描くたび：今の時刻までの映像を1枚出す。</summary>
    void OnRendering(object? sender, EventArgs e)
    {
        if (_session is not { } s || _bitmap == null || _disposed) return;
        if (s.Error is { } err) { s.Error = null; Failed?.Invoke(err); return; }
        if (!s.Started)
        {
            // まだ時計を動かしていない：最初の1枚だけ出しておく（シーク後の一時停止中もその場面が見える）
            if (!s.FirstShown && s.TryTake(out var first)) { Draw(first); s.FirstShown = true; }
            if (_playing && s.ReadyToStart) s.StartClock();
            return;
        }
        var clock = s.Position;
        Frame? show = null;
        while (s.TryPeek(out var f) && f.Pts <= clock)
        {
            s.TryTake(out f);
            if (show != null) s.Return(show);
            show = f;
        }
        if (show != null) Draw(show);
        if (!_endedRaised && s.Finished)
        {
            _endedRaised = true;
            _playing = false;
            s.Pause();
            Ended?.Invoke();
        }
    }

    void Draw(Frame f)
    {
        _bitmap!.WritePixels(new Int32Rect(0, 0, _w, _h), f.Data, _w * 4, 0);
        _session?.Return(f);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hooked) CompositionTarget.Rendering -= OnRendering;
        _session?.Dispose();
        _session = null;
    }

    // ---------------------------------------------------------------------------------

    /// <summary>ffmpeg で長さ・映像の大きさ・フレームレート・音声の有無を調べる。</summary>
    internal static (int W, int H, double Fps, bool Audio, TimeSpan Duration)? Probe(string ffmpeg, string path)
    {
        string err;
        try
        {
            var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
            // -protocol_whitelist file: 動画の中に仕込まれた再生リストなどから、ネットや別の場所を読みに行かせない（サムネイル作成と同じ）
            foreach (var a in new[] { "-hide_banner", "-nostdin", "-protocol_whitelist", "file", "-i", path }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var task = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return null; }
            err = task.Result;
        }
        catch { return null; }

        // 行の頭の「Stream #」だけを見る（タイトルなどのタグに「Stream #0:0: Video: …」と書いて大きさをごまかされないように）
        var video = Regex.Match(err, @"^\s*Stream #\S+.*?: Video: (?<v>.*)", RegexOptions.Multiline);
        if (!video.Success || video.Groups["v"].Value.Contains("attached pic")) return null;
        var v = video.Groups["v"].Value;
        var size = Regex.Match(v, @"(?<![\w])(\d{2,5})x(\d{2,5})(?![\w])");
        if (!size.Success) return null;
        int w = int.Parse(size.Groups[1].Value), h = int.Parse(size.Groups[2].Value);
        double dispW = w;
        var sar = Regex.Match(v, @"SAR (\d+):(\d+)");
        if (sar.Success && int.Parse(sar.Groups[2].Value) > 0 && int.Parse(sar.Groups[1].Value) > 0)
            dispW = w * double.Parse(sar.Groups[1].Value) / double.Parse(sar.Groups[2].Value);
        var rot = Regex.Match(err, @"^\s*.*rotation of (-?[\d.]+) degrees", RegexOptions.Multiline);
        if (rot.Success && Math.Abs(Math.Abs(double.Parse(rot.Groups[1].Value, CultureInfo.InvariantCulture)) % 180 - 90) < 1)
            (dispW, h) = (h, (int)Math.Round(dispW));
        double fps = 30;
        var f = Regex.Match(v, @"([\d.]+) fps");
        if (!f.Success) f = Regex.Match(v, @"([\d.]+)k? tbr");
        if (f.Success && double.TryParse(f.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fv) && fv is > 1 and < 241) fps = fv;
        fps = Math.Min(fps, 60); // 描くのは画面の更新に合わせて最大 60 枚
        bool audio = Regex.IsMatch(err, @"^\s*Stream #\S+.*?: Audio: ", RegexOptions.Multiline);
        var dur = Regex.Match(err, @"^\s*Duration: (\d{1,7}):(\d+):(\d+(?:\.\d+)?)", RegexOptions.Multiline);
        var duration = dur.Success
            ? TimeSpan.FromHours(int.Parse(dur.Groups[1].Value)) + TimeSpan.FromMinutes(int.Parse(dur.Groups[2].Value))
              + TimeSpan.FromSeconds(double.Parse(dur.Groups[3].Value, CultureInfo.InvariantCulture))
            : TimeSpan.Zero;

        // 大きすぎる映像は 1920×1080 に収まるように縮める（描く量を抑える）。大きさは偶数に
        double scale = Math.Min(1, Math.Min(1920 / dispW, 1080.0 / h));
        int outW = Math.Max(2, (int)Math.Round(dispW * scale / 2) * 2);
        int outH = Math.Max(2, (int)Math.Round(h * scale / 2) * 2);
        return (outW, outH, fps, audio, duration);
    }

    sealed class Frame(byte[] data, TimeSpan pts)
    {
        public byte[] Data { get; } = data;
        public TimeSpan Pts { get; } = pts;
    }

    /// <summary>ある位置から再生する1回分（シークするたびに作り直す）。</summary>
    sealed class Session : IDisposable
    {
        readonly FfmpegBackend _owner;
        readonly TimeSpan _start;
        readonly int _frameBytes;
        readonly ConcurrentQueue<Frame> _frames = new();
        readonly SemaphoreSlim _slots = new(8, 8); // 先に読んでおく映像は 8 枚まで
        readonly CancellationTokenSource _cts = new();
        readonly Stopwatch _sw = new();
        readonly Process? _video, _audio;
        readonly WaveOut? _wave;
        volatile bool _videoEof, _audioEof;
        bool _paused = true;
        long _audioBase;            // 音声が先に終わったときの時計の続き
        TimeSpan _audioEndAt;
        bool _audioDrained;

        public bool Started { get; private set; }
        public bool FirstShown { get; set; }
        public string? Error { get; set; }
        public bool NoAudioDevice { get; }

        public Session(FfmpegBackend owner, TimeSpan start)
        {
            _owner = owner;
            _start = start;
            _frameBytes = owner._w * owner._h * 4;
            var ss = start.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            _video = Run(["-ss", ss, "-i", owner._path, "-map", "0:v:0", "-an", "-sn", "-dn",
                          "-vf", $"scale={owner._w}:{owner._h}:flags=bicubic,setsar=1",
                          "-r", owner._fps.ToString("0.###", CultureInfo.InvariantCulture),
                          "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1"]);
            if (_video == null) { Error = Loc.T("ffmpeg を起動できませんでした"); _videoEof = _audioEof = true; return; }
            new Thread(ReadVideo) { IsBackground = true, Name = "ffmpeg video" }.Start();

            if (owner._hasAudio)
            {
                _wave = WaveOut.TryOpen(Rate, 2);
                if (_wave == null) NoAudioDevice = true;
            }
            if (_wave != null)
            {
                _wave.Pause(); // 映像の用意ができてから鳴らす
                _audio = Run(["-ss", ss, "-i", owner._path, "-map", "0:a:0", "-vn", "-sn", "-dn",
                              "-ac", "2", "-ar", Rate.ToString(), "-f", "s16le", "pipe:1"]);
                if (_audio != null) new Thread(ReadAudio) { IsBackground = true, Name = "ffmpeg audio" }.Start();
                else _audioEof = true;
            }
            else _audioEof = true;
        }

        Process? Run(string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo(_owner._ffmpeg)
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                };
                // -protocol_whitelist file: 動画の中に仕込まれた再生リストなどから、ネットや別の場所を読みに行かせない
                foreach (var a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error", "-protocol_whitelist", "file" }) psi.ArgumentList.Add(a);
                foreach (var a in args) psi.ArgumentList.Add(a);
                var p = Process.Start(psi)!;
                p.ErrorDataReceived += (_, _) => { };
                p.BeginErrorReadLine();
                return p;
            }
            catch { return null; }
        }

        void ReadVideo()
        {
            var ct = _cts.Token;
            try
            {
                var stream = _video!.StandardOutput.BaseStream;
                long n = 0;
                while (!ct.IsCancellationRequested)
                {
                    _slots.Wait(ct);
                    var buf = ArrayPool<byte>.Shared.Rent(_frameBytes);
                    int got = 0;
                    while (got < _frameBytes)
                    {
                        int r = stream.Read(buf, got, _frameBytes - got);
                        if (r <= 0) break;
                        got += r;
                    }
                    if (got < _frameBytes) { ArrayPool<byte>.Shared.Return(buf); _slots.Release(); break; }
                    _frames.Enqueue(new Frame(buf, _start + TimeSpan.FromSeconds(n / _owner._fps)));
                    n++;
                }
            }
            catch { }
            _videoEof = true;
        }

        void ReadAudio()
        {
            var ct = _cts.Token;
            var buf = new byte[WaveOut.BufferBytes];
            try
            {
                var stream = _audio!.StandardOutput.BaseStream;
                while (!ct.IsCancellationRequested)
                {
                    int got = 0;
                    while (got < buf.Length)
                    {
                        int r = stream.Read(buf, got, buf.Length - got);
                        if (r <= 0) break;
                        got += r;
                    }
                    got -= got % 4;
                    if (got <= 0) break;
                    ApplyVolume(buf, got, _owner._muted ? 0 : _owner._volume);
                    if (!_wave!.Write(buf, got, ct)) break;
                }
            }
            catch { }
            _audioEof = true;
        }

        static void ApplyVolume(byte[] buf, int count, double volume)
        {
            if (volume >= 0.999) return;
            var samples = MemoryMarshal.Cast<byte, short>(buf.AsSpan(0, count));
            if (volume <= 0) { samples.Clear(); return; }
            // 耳に自然に聞こえるよう、音量のつまみは2乗で効かせる
            double k = volume * volume;
            for (int i = 0; i < samples.Length; i++) samples[i] = (short)(samples[i] * k);
        }

        /// <summary>映像が1枚以上あり、音声も少したまっていれば始められる。</summary>
        public bool ReadyToStart => (!_frames.IsEmpty || _videoEof) && (_wave == null || _audioEof || _wave.QueuedCount >= 3);

        public void StartClock()
        {
            Started = true;
            Resume();
        }

        public void Resume()
        {
            if (!Started) return; // 時計はまだ（用意ができたら描く側が始める）
            if (!_paused) return;
            _paused = false;
            _wave?.Restart();
            _sw.Start();
        }

        public void Pause()
        {
            if (_paused) return;
            _paused = true;
            _wave?.Pause();
            _sw.Stop();
        }

        /// <summary>今の再生位置（音声があれば音声の進み、無ければ時計）。</summary>
        public TimeSpan Position
        {
            get
            {
                if (!Started) return _start;
                if (_wave != null && !_audioDrained)
                {
                    long bytes = _wave.PlayedBytes;
                    var pos = _start + TimeSpan.FromSeconds(bytes / (double)BytesPerSecond);
                    // 音声が先に終わった（映像の方が長い）：そこからは時計で進める
                    if (_audioEof && _wave.QueuedCount == 0)
                    {
                        _audioDrained = true;
                        _audioEndAt = pos;
                        _audioBase = _sw.ElapsedTicks;
                    }
                    return pos;
                }
                if (_wave != null)
                    return _audioEndAt + TimeSpan.FromSeconds((_sw.ElapsedTicks - _audioBase) / (double)Stopwatch.Frequency);
                return _start + _sw.Elapsed;
            }
        }

        public bool Finished => _videoEof && _frames.IsEmpty && (_wave == null || (_audioEof && _wave.QueuedCount == 0));

        public bool TryPeek(out Frame f) => _frames.TryPeek(out f!);
        public bool TryTake(out Frame f) => _frames.TryDequeue(out f!);

        public void Return(Frame f)
        {
            ArrayPool<byte>.Shared.Return(f.Data);
            try { _slots.Release(); } catch (SemaphoreFullException) { }
        }

        public void Dispose()
        {
            _cts.Cancel();
            foreach (var p in new[] { _video, _audio })
            {
                if (p == null) continue;
                try { if (!p.HasExited) p.Kill(); } catch { }
                p.Dispose();
            }
            _wave?.Dispose();
            while (_frames.TryDequeue(out var f)) ArrayPool<byte>.Shared.Return(f.Data);
        }
    }
}

// =====================================================================================
//  音声の出力（Windows の waveOut。PCM 16bit）
// =====================================================================================

public sealed class WaveOut : IDisposable
{
    public const int BufferBytes = 48000 * 4 / 20; // 50ms
    const int Buffers = 8;
    const int WHDR_DONE = 1;

    readonly IntPtr _handle;
    readonly IntPtr[] _headers = new IntPtr[Buffers];
    readonly IntPtr[] _data = new IntPtr[Buffers];
    readonly bool[] _queued = new bool[Buffers];
    readonly object _lock = new();
    bool _disposed;
    // waveOutGetPosition のバイト数は 32bit（48kHz ステレオで約 6 時間で一周する）。一周した分を足して返す
    uint _lastPos;
    long _wraps;

    WaveOut(IntPtr handle)
    {
        _handle = handle;
        for (int i = 0; i < Buffers; i++)
        {
            _headers[i] = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());
            _data[i] = Marshal.AllocHGlobal(BufferBytes);
        }
    }

    public static WaveOut? TryOpen(int rate, int channels)
    {
        var fmt = new WAVEFORMATEX
        {
            wFormatTag = 1, nChannels = (ushort)channels, nSamplesPerSec = (uint)rate,
            nAvgBytesPerSec = (uint)(rate * channels * 2), nBlockAlign = (ushort)(channels * 2), wBitsPerSample = 16,
        };
        return waveOutOpen(out var h, unchecked((uint)-1), ref fmt, IntPtr.Zero, IntPtr.Zero, 0) == 0 ? new WaveOut(h) : null;
    }

    /// <summary>空いている入れ物に入れて鳴らす（空きが無ければ待つ）。止められたら false。</summary>
    public bool Write(byte[] buf, int count, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            lock (_lock)
            {
                if (_disposed) return false;
                for (int i = 0; i < Buffers; i++)
                {
                    if (_queued[i])
                    {
                        if ((Header(i).dwFlags & WHDR_DONE) == 0) continue;
                        waveOutUnprepareHeader(_handle, _headers[i], Marshal.SizeOf<WAVEHDR>());
                        _queued[i] = false;
                    }
                    Marshal.Copy(buf, 0, _data[i], count);
                    var hdr = new WAVEHDR { lpData = _data[i], dwBufferLength = (uint)count };
                    Marshal.StructureToPtr(hdr, _headers[i], false);
                    waveOutPrepareHeader(_handle, _headers[i], Marshal.SizeOf<WAVEHDR>());
                    waveOutWrite(_handle, _headers[i], Marshal.SizeOf<WAVEHDR>());
                    _queued[i] = true;
                    return true;
                }
            }
            Thread.Sleep(5);
        }
        return false;
    }

    WAVEHDR Header(int i) => Marshal.PtrToStructure<WAVEHDR>(_headers[i]);

    /// <summary>まだ鳴らし終わっていない入れ物の数。</summary>
    public int QueuedCount
    {
        get
        {
            lock (_lock)
            {
                if (_disposed) return 0;
                int n = 0;
                for (int i = 0; i < Buffers; i++)
                    if (_queued[i] && (Header(i).dwFlags & WHDR_DONE) == 0) n++;
                return n;
            }
        }
    }

    /// <summary>鳴らし終えたバイト数（開いてから）。</summary>
    public long PlayedBytes
    {
        get
        {
            lock (_lock)
            {
                if (_disposed) return 0;
                var t = new MMTIME { wType = 4 }; // TIME_BYTES
                waveOutGetPosition(_handle, ref t, Marshal.SizeOf<MMTIME>());
                if (t.cb < _lastPos && _lastPos - t.cb > 0x8000_0000u) _wraps++;
                _lastPos = t.cb;
                return (_wraps << 32) + t.cb;
            }
        }
    }

    public void Pause() { lock (_lock) if (!_disposed) waveOutPause(_handle); }
    public void Restart() { lock (_lock) if (!_disposed) waveOutRestart(_handle); }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            waveOutReset(_handle);
            for (int i = 0; i < Buffers; i++)
            {
                if (_queued[i]) waveOutUnprepareHeader(_handle, _headers[i], Marshal.SizeOf<WAVEHDR>());
                Marshal.FreeHGlobal(_headers[i]);
                Marshal.FreeHGlobal(_data[i]);
            }
            waveOutClose(_handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WAVEFORMATEX
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags, dwLoops;
        public IntPtr lpNext, reserved;
    }

    [StructLayout(LayoutKind.Explicit, Size = 12)]
    struct MMTIME
    {
        [FieldOffset(0)] public uint wType;
        [FieldOffset(4)] public uint cb;
    }

    [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr hwo, uint device, ref WAVEFORMATEX fmt, IntPtr callback, IntPtr instance, int flags);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr hwo, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveOutPause(IntPtr hwo);
    [DllImport("winmm.dll")] static extern int waveOutRestart(IntPtr hwo);
    [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr hwo);
    [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr hwo);
    [DllImport("winmm.dll")] static extern int waveOutGetPosition(IntPtr hwo, ref MMTIME time, int size);
}
