using System.IO;
using System.Windows.Media;
using System.Windows.Threading;

namespace VideoShelf;

/// <summary>
/// アプリ内の音楽プレーヤー（ミニプレーヤーの中身）。キューは再生を始めたときの一覧の並び。
/// UI スレッドで使う。
/// </summary>
public sealed class MusicPlayer
{
    // MediaPlayer は最初に曲を再生するときに作る。起動時に作ると、音声の出力先が無い PC などで
    // 画面の描画（GPU）が止まって真っ白になることがあるため
    MediaPlayer? _player;
    MediaPlayer _mp => _player ??= CreatePlayer();
    double _volume = 0.8;
    bool _muted;
    List<VideoItem> _queue = new();
    List<int> _order = new();   // 再生順（シャッフル時は入れ替えた順）
    int _pos = -1;              // _order の中の位置
    int _failures;              // 続けて開けなかった数（全部だめなら止める）
    int _generation;
    VideoItem? _opening;        // 開いている最中の曲（開けたら再生回数を数える）
    bool _needsReopen;          // 開けなかった曲：再生ボタンでもう一度開く
    bool _pausedForPreview;     // プレビュー・試聴のために一時停止している（終わったら続きから再開する）
    DispatcherTimer? _fade;     // 一時停止・再開のときの音量の変化
    readonly Random _random = new();

    /// <summary>音声の出力先（スピーカー・ヘッドホン）が無いときのエラー。</summary>
    const int NoAudioDevice = unchecked((int)0xC00D11BA);

    public VideoItem? Current { get; private set; }
    public bool IsPlaying { get; private set; }
    public bool IsOpening { get; private set; }

    /// <summary>"Off" / "All" / "One"。</summary>
    public string Repeat { get; set; } = "All";

    bool _shuffle;
    public bool Shuffle
    {
        get => _shuffle;
        set
        {
            if (_shuffle == value) return;
            _shuffle = value;
            RebuildOrder(keepCurrent: true);
            StateChanged?.Invoke();
        }
    }

    public double Volume
    {
        get => _volume;
        set { _volume = Math.Clamp(value, 0, 1); if (_player != null && _fade == null) _player.Volume = _volume; }
    }

    /// <summary>プレビュー・試聴のために一時停止中か。</summary>
    public bool PausedForPreview => _pausedForPreview;

    /// <summary>
    /// プレビュー・試聴を始めるので、すっと音を小さくして一時停止する。止めたら true（再生中でなければ false）。
    /// あとで <see cref="ResumeAfterPreview"/> で続きから再開する（その前に再生・停止などを操作したら再開しない）。
    /// </summary>
    public bool PauseForPreview()
    {
        if (Current == null || !IsPlaying || IsOpening || _player == null) return false;
        IsPlaying = false;
        _pausedForPreview = true;
        FadeVolume(0, 250, () => { if (_pausedForPreview && !IsPlaying) _player?.Pause(); });
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>プレビュー・試聴が終わった：一時停止した曲を続きから、音を少しずつ大きくして再開する。</summary>
    public void ResumeAfterPreview()
    {
        if (!_pausedForPreview) return;
        _pausedForPreview = false;
        if (Current == null || IsPlaying || _player == null) { CancelFade(); return; }
        _fade?.Stop();
        _fade = null;
        PlayFromPause(_player);
        IsPlaying = true;
        FadeVolume(-1, 600);
        StateChanged?.Invoke();
    }

    /// <summary>再生・一時停止・曲送りなどを操作した：プレビューのための一時停止は終わり（あとで勝手に再開しない）。</summary>
    void EndPreviewPause()
    {
        _pausedForPreview = false;
        CancelFade();
    }

    /// <summary>音量を to まで ms ミリ秒で変える（to が負なら設定の音量まで）。</summary>
    void FadeVolume(double to, int ms, Action? done = null)
    {
        _fade?.Stop();
        if (_player is not { } mp) return;
        double from = mp.Volume;
        var start = DateTime.UtcNow;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        t.Tick += (_, _) =>
        {
            double k = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / ms);
            double target = to < 0 ? _volume : to;
            mp.Volume = from + (target - from) * k;
            if (k < 1) return;
            t.Stop();
            if (_fade == t) _fade = null;
            done?.Invoke();
        };
        _fade = t;
        t.Start();
    }

    void CancelFade()
    {
        _fade?.Stop();
        _fade = null;
        if (_player != null) _player.Volume = _volume;
    }

    public bool IsMuted
    {
        get => _muted;
        set { _muted = value; if (_player != null) _player.IsMuted = value; StateChanged?.Invoke(); }
    }

    public TimeSpan Position
    {
        get
        {
            var pos = _player?.Position ?? TimeSpan.Zero;
            // 一時停止から再開した直後、Windows の再生部品が一瞬だけ 0 を返すことがある（バーが先頭へ飛んで戻る）。
            // 再開してすぐの間は、止めていた位置より前の値は使わない
            if (_resumeHoldUntil > DateTime.UtcNow && pos < _resumeFrom) return _resumeFrom;
            return pos;
        }
    }
    TimeSpan _resumeFrom;
    DateTime _resumeHoldUntil;

    /// <summary>一時停止から再生を再開する（直後の位置の読み違いを抑える）。</summary>
    void PlayFromPause(MediaPlayer mp)
    {
        _resumeFrom = mp.Position;
        _resumeHoldUntil = DateTime.UtcNow.AddMilliseconds(500);
        mp.Play();
    }
    public TimeSpan Duration => _player is { NaturalDuration.HasTimeSpan: true } p ? p.NaturalDuration.TimeSpan : Current?.Duration ?? TimeSpan.Zero;
    public int QueueCount => _queue.Count;
    public int QueueIndex => _pos;

    /// <summary>再生・一時停止・曲の切り替えなど（表示の更新用）。</summary>
    public event Action? StateChanged;
    /// <summary>曲の再生が始まった（再生回数を数える）。</summary>
    public event Action<VideoItem>? TrackStarted;
    /// <summary>開けなかったなど（ステータス表示用）。</summary>
    public event Action<string>? Message;

    MediaPlayer CreatePlayer()
    {
        var mp = new MediaPlayer { Volume = _volume, IsMuted = _muted };
        mp.MediaOpened += (_, _) =>
        {
            IsOpening = false;
            _failures = 0;
            if (_opening is { } started) { _opening = null; TrackStarted?.Invoke(started); }
            StateChanged?.Invoke();
        };
        mp.MediaEnded += (_, _) => OnEnded();
        mp.MediaFailed += (_, e) =>
        {
            IsOpening = false;
            _opening = null;
            if (e.ErrorException?.HResult == NoAudioDevice)
            {
                // どの曲でも同じなので次へ進まず止めておく（つないだら ▶ でもう一度）
                mp.Close();
                IsPlaying = false;
                _needsReopen = true;
                Message?.Invoke(Loc.T("音声の出力先（スピーカー・ヘッドホン）が見つからないため再生できません。接続や Windows のサウンド設定を確認してから ▶ を押してください。"));
                StateChanged?.Invoke();
                return;
            }
            Message?.Invoke(Loc.F("再生できませんでした: {0}（{1}）", Current?.Name, e.ErrorException?.Message));
            if (++_failures >= Math.Max(1, _queue.Count)) { Stop(); return; }
            Advance(+1, userAction: false);
        };
        return mp;
    }

    /// <summary>一覧（queue）の start から再生する。</summary>
    public void Play(IReadOnlyList<VideoItem> queue, VideoItem start)
    {
        EndPreviewPause();
        _queue = queue.ToList();
        if (!_queue.Contains(start)) _queue.Insert(0, start);
        _failures = 0;
        RebuildOrder(keepCurrent: false, first: _queue.IndexOf(start));
        _pos = _order.IndexOf(_queue.IndexOf(start));
        _ = OpenCurrentAsync();
    }

    public void TogglePlayPause()
    {
        if (Current == null) return;
        EndPreviewPause();
        if (_needsReopen && !IsPlaying) { _ = OpenCurrentAsync(); return; }
        if (IsPlaying) { _mp.Pause(); IsPlaying = false; }
        else { PlayFromPause(_mp); IsPlaying = true; }
        StateChanged?.Invoke();
    }

    public void Next() { EndPreviewPause(); Advance(+1, userAction: true); }

    /// <summary>3秒以上再生していたら曲の頭へ、そうでなければ前の曲へ。</summary>
    public void Previous()
    {
        if (Current == null) return;
        EndPreviewPause();
        if (Position > TimeSpan.FromSeconds(3)) { Seek(TimeSpan.Zero); return; }
        Advance(-1, userAction: true);
    }

    public void Seek(TimeSpan position)
    {
        if (Current == null) return;
        _resumeHoldUntil = default; // 前へ戻す操作は、そのまま反映する
        _mp.Position = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        EndPreviewPause();
        _generation++;
        _player?.Stop();
        _player?.Close();
        IsPlaying = false;
        IsOpening = false;
        SetCurrent(null);
        StateChanged?.Invoke();
    }

    void OnEnded()
    {
        if (Repeat == "One") { Seek(TimeSpan.Zero); _mp.Play(); TrackStarted?.Invoke(Current!); return; }
        Advance(+1, userAction: false);
    }

    void Advance(int step, bool userAction)
    {
        if (_order.Count == 0) { Stop(); return; }
        int next = _pos + step;
        if (next >= _order.Count)
        {
            // 最後まで来た：全曲リピートなら先頭へ（シャッフルなら並べ直す）。そうでなければ止める
            if (Repeat != "All" && !userAction) { _mp.Stop(); IsPlaying = false; StateChanged?.Invoke(); return; }
            if (_shuffle) RebuildOrder(keepCurrent: false);
            next = 0;
        }
        else if (next < 0)
        {
            next = Repeat == "All" ? _order.Count - 1 : 0;
        }
        _pos = next;
        _ = OpenCurrentAsync();
    }

    void RebuildOrder(bool keepCurrent, int first = -1)
    {
        var current = keepCurrent && _pos >= 0 && _pos < _order.Count ? _order[_pos] : first;
        _order = Enumerable.Range(0, _queue.Count).ToList();
        if (_shuffle)
        {
            for (int i = _order.Count - 1; i > 0; i--)
            {
                int j = _random.Next(i + 1);
                (_order[i], _order[j]) = (_order[j], _order[i]);
            }
            // 今の曲（最初の曲）をシャッフル順の先頭に
            if (current >= 0) { _order.Remove(current); _order.Insert(0, current); }
            _pos = current >= 0 ? 0 : -1;
        }
        else
        {
            _pos = current;
        }
    }

    async Task OpenCurrentAsync()
    {
        if (_pos < 0 || _pos >= _order.Count) return;
        var item = _queue[_order[_pos]];
        int gen = ++_generation;
        SetCurrent(item);
        IsOpening = true;
        IsPlaying = true;
        StateChanged?.Invoke();

        // NAS などで待たされても画面が固まらないように、場所の確認は裏で
        var path = await Task.Run(() => item.Locations.FirstOrDefault(File.Exists));
        if (gen != _generation) return;
        if (path == null)
        {
            IsOpening = false;
            Message?.Invoke(Loc.F("ファイルが見つかりません: {0}", item.Name));
            if (++_failures >= Math.Max(1, _queue.Count)) { Stop(); return; }
            Advance(+1, userAction: false);
            return;
        }
        _needsReopen = false;
        _opening = item;
        _mp.Open(new Uri(path));
        _mp.Play();
    }

    void SetCurrent(VideoItem? item)
    {
        if (Current == item) return;
        if (Current != null) Current.IsNowPlaying = false;
        Current = item;
        if (item != null) item.IsNowPlaying = true;
    }
}
