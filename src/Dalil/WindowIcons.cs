using System.Runtime.InteropServices;
using Dalil.Core;
using Shubbak.Core.Diagnostics;
using Shubbak.Ui.Layout;
using Shubbak.Ui.Rendering;

namespace Dalil;

/// <summary>One UI-owned cache, and at most one background read for the visible rows.</summary>
internal sealed class WindowIcons(WmConnection connection, Action<Action> post) : IAsyncDisposable
{
    private const int Capacity = 512;
    internal const int MaximumBytes = 8 * 1024 * 1024;
    private readonly Dictionary<long, (ImageBitmap? Image, LinkedListNode<long> Order)> _icons = [];
    private readonly LinkedList<long> _recency = new();
    private List<long> _visible = [], _scratch = [];
    private int _generation;
    private int _size;
    private bool _dirty = true, _repaint;
    private CancellationTokenSource? _active;
    private Task _worker = Task.CompletedTask;
    internal int RetainedBytes { get; private set; }
    internal ImageBitmap? Get(long handle) => _icons.GetValueOrDefault(handle).Image;

    internal void RetryMissing() => _dirty = true;

    internal void InvalidatePending()
    {
        _dirty = true;
        _generation++;
        _active?.Cancel();
    }

    internal void Clear()
    {
        InvalidatePending();
        _icons.Clear();
        _recency.Clear();
        RetainedBytes = 0;
    }

    internal void Forget(long handle)
    {
        Remove(handle);
        if (_visible.Contains(handle)) InvalidatePending();
    }

    private void Remove(long handle)
    {
        if (!_icons.Remove(handle, out var old)) return;
        _recency.Remove(old.Order);
        RetainedBytes -= Bytes(old.Image);
    }

    // Called after the message queue has drained. Cold pixels may cause a later
    // repaint; they never gate installing, choosing, or drawing the current list.
    internal bool Update(PaletteModel model, int rows, int size)
    {
        if (rows > 0 && size != _size) { Clear(); _size = size; }
        if (size <= 0) rows = 0;
        var (first, count) = model.VisibleWindow(rows);
        _scratch.Clear();
        for (int i = first; i < first + count; i++)
            if (model.Rows[i].Entry.IconHandle is { } handle) _scratch.Add(handle);
        if (!CollectionsMarshal.AsSpan(_scratch).SequenceEqual(CollectionsMarshal.AsSpan(_visible)))
        {
            (_visible, _scratch) = (_scratch, _visible);
            InvalidatePending();
        }
        if (_dirty && _active is null)
        {
            _dirty = false;
            List<long>? missing = null;
            foreach (long handle in _visible)
            {
                if (_icons.TryGetValue(handle, out var hit))
                {
                    _recency.Remove(hit.Order);
                    _recency.AddLast(hit.Order);
                }
                else if (!(missing?.Contains(handle) ?? false)) (missing ??= []).Add(handle);
            }
            if (missing is not null) Start(missing);
        }
        bool repaint = _repaint;
        _repaint = false;
        return repaint;
    }

    private void Start(List<long> handles)
    {
        var batch = new CancellationTokenSource();
        _active = batch;
        int generation = _generation;
        int size = _size;
        _worker = Task.Run(async () =>
        {
            try
            {
                await connection.ReadIconsAsync(handles, 32, (handle, image) =>
                {
                    // Retain the pixels the row actually draws, at this display's
                    // DPI. Don't enlarge a small original just to keep more memory.
                    if (image is not null && (long)size * size < image.Pixels.Length)
                        image = BitmapResampler.Resize(image, size, size);
                    post(() => { if (generation == _generation) Remember(handle, image); });
                }, batch.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (batch.IsCancellationRequested) { }
            catch (Exception ex) { Log.Debug(LogCategory.Ipc, $"icon batch ended: {ex.Message}"); }
            finally
            {
                post(() =>
                {
                    if (_active != batch) return;
                    _active = null;
                    batch.Dispose();
                });
            }
        });
    }

    private static int Bytes(ImageBitmap? image) => image is null ? 0 : checked(image.Pixels.Length * sizeof(uint));

    private void Remember(long handle, ImageBitmap? image)
    {
        int bytes = Bytes(image);
        if (bytes > MaximumBytes) return;
        while (_icons.Count >= Capacity || RetainedBytes + (long)bytes > MaximumBytes)
        {
            Remove(_recency.First!.Value);
        }
        _icons.Add(handle, (image, _recency.AddLast(handle)));
        RetainedBytes += bytes;
        _repaint |= image is not null;
    }

    public async ValueTask DisposeAsync()
    {
        Clear();
        var active = _active;
        _active = null;
        await _worker.ConfigureAwait(false);
        active?.Dispose();
    }
}
