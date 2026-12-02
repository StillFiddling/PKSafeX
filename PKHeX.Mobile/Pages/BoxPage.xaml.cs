using PKHeX.Core;
using PKHeX.Drawing.Mobile.Sprites;
using PKHeX.Mobile.Services;
using SkiaSharp;
using SkiaSharp.Views.Maui;
using SkiaSharp.Views.Maui.Controls;

namespace PKHeX.Mobile.Pages;

public partial class BoxPage : ContentPage
{
    private const int Columns = 6;
    private const int Rows = 5;

    private readonly FileSystemSpriteRenderer _sprites = new();
    private SaveFile? _sav;
    private PKM[] _currentBox = [];
    private int _boxIndex;

    private readonly SessionState _session;

    public BoxPage(SessionState session)
    {
        _session = session;
        InitializeComponent();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        var sav = _session.ActiveSave;
        if (sav is null) return;

        bool freshLoad = _sav != sav;
        _sav = sav;
        if (freshLoad) _boxIndex = 0;

        LoadBox(_boxIndex);
    }

    private int _loadSeq;
    private readonly SpritePreloadLoop _netLoop = new();
    // 每补好一只就重绘一次，200ms 合并，图"陆续"出现而不是等整箱跑完
    private Action? _throttledRepaint;
    private Action ThrottledRepaint
        => _throttledRepaint ??= SpritePreloadLoop.Coalesce(() => BoxCanvas.InvalidateSurface());

    protected override void OnDisappearing()
    {
        _netLoop.Cancel();
        base.OnDisappearing();
    }

    private async void LoadBox(int box)
    {
        if (_sav is null)
            return;

        int seq = ++_loadSeq;
        _currentBox = _sav.GetBoxData(box);
        BoxNameLabel.Text = _sav is IBoxDetailName named
            ? named.GetBoxName(box)
            : $"Box {box + 1}";

        // 先画一帧（只读磁盘已有 + APK 内置图，绝不等网络），网络补图放后台，
        // 切箱不再被"主源→代理→CDN、每源重试两次"的下载链卡住。
        BoxCanvas.InvalidateSurface();
        await _sprites.PreloadLocalAsync(_currentBox);
        if (seq != _loadSeq) return;
        BoxCanvas.InvalidateSurface();

        var boxArr = _currentBox;
        var slots = boxArr.Select(p => ((ushort)p.Species, p.Form, p.IsShiny)).ToArray();
        // 用户从首页重新点进来 = 主动重试：清掉上次失败留下的 10 秒退避，立刻再试一次
        HomeSpriteCacheService.ResetBackoff(slots);
        _netLoop.Start(
            fetch:       () => _sprites.PreloadBoxAsync(boxArr, ThrottledRepaint),
            stillRelevant: () => seq == _loadSeq,
            stillMissing:  () => HomeSpriteCacheService.HasMissing(slots),
            onUpdated:     () => BoxCanvas.InvalidateSurface());
    }

    private void OnPrevBox(object sender, EventArgs e)
    {
        if (_sav is null || _boxIndex <= 0)
            return;
        LoadBox(--_boxIndex);
    }

    private void OnNextBox(object sender, EventArgs e)
    {
        if (_sav is null || _boxIndex >= _sav.BoxCount - 1)
            return;
        LoadBox(++_boxIndex);
    }

    private void OnBoxPaintSurface(object sender, SKPaintSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        if (_currentBox.Length == 0)
            return;

        float slotW = (float)e.Info.Width / Columns;
        float slotH = (float)e.Info.Height / Rows;
        const float pad = 3f;

        for (int i = 0; i < _currentBox.Length; i++)
        {
            int col = i % Columns;
            int row = i / Columns;
            float x = col * slotW;
            float y = row * slotH;

            var pk = _currentBox[i];

            // Slot background
            using var bgPaint = new SKPaint
            {
                Color = new SKColor(240, 240, 240, 180),
                IsAntialias = true,
            };
            canvas.DrawRoundRect(x + pad, y + pad, slotW - pad * 2, slotH - pad * 2, 6, 6, bgPaint);

            if (pk.Species == 0)
                continue;

            // Draw sprite scaled into slot (do NOT dispose — bitmap is owned by renderer cache)
            var sprite = _sprites.GetSprite(pk);
            var dest = SKRect.Create(x + pad, y + pad, slotW - pad * 2, slotH - pad * 2);
            canvas.DrawBitmap(sprite, dest);
        }
    }

    private async void OnBoxTapped(object sender, TappedEventArgs e)
    {
        if (_sav is null || sender is not View view)
            return;

        var point = e.GetPosition(view);
        if (point is null)
            return;

        float slotW = (float)view.Width / Columns;
        float slotH = (float)view.Height / Rows;
        int col = (int)(point.Value.X / slotW);
        int row = (int)(point.Value.Y / slotH);
        int index = row * Columns + col;

        if ((uint)index >= (uint)_currentBox.Length)
            return;

        var pk = _currentBox[index];
        if (pk.Species == 0)
            return;

        await Shell.Current.GoToAsync($"{nameof(PkmEditorPage)}?box={_boxIndex}&slot={index}");
    }
}
