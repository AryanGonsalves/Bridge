using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Bridge.Core.Sync;

namespace Bridge.Windows;

/// <summary>A clipboard item read from or written to the Windows clipboard.</summary>
internal sealed record LocalClip(string? Text, byte[]? Png)
{
    public string Hash => Text is not null ? ClipFactory.HashText(Text) : ClipFactory.HashBytes(Png!);
}

/// <summary>
/// Listens for WM_CLIPBOARDUPDATE on a hidden message-only window and reads the new clipboard content.
/// Skips content that apps mark as private (password managers) and changes Bridge made itself.
/// Must be created and used on the UI (STA) thread.
/// </summary>
internal sealed class ClipboardWatcher : NativeWindow, IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int MaxTextChars = 1_000_000;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    // Formats apps set to keep content out of clipboard managers and history.
    private const string ExcludeFormat = "ExcludeClipboardContentFromMonitorProcessing";
    private const string HistoryFormat = "CanIncludeInClipboardHistory";
    private const string CloudFormat = "CanUploadToCloudClipboard";
    private const string ViewerIgnoreFormat = "Clipboard Viewer Ignore";

    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 200 };
    private DateTime _suppressUntil = DateTime.MinValue;
    private string? _lastHash;

    public event Action<LocalClip>? Changed;

    public ClipboardWatcher()
    {
        CreateHandle(new CreateParams { Parent = HWND_MESSAGE });
        if (!AddClipboardFormatListener(Handle))
            AppLog.Error($"AddClipboardFormatListener failed ({Marshal.GetLastWin32Error()})");
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            ReadAndRaise();
        };
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_CLIPBOARDUPDATE)
        {
            _debounce.Stop();
            _debounce.Start(); // apps often write several formats in a burst
        }
        base.WndProc(ref m);
    }

    /// <summary>Writes an item from the phone to the clipboard without echoing it back.</summary>
    public void Apply(LocalClip clip)
    {
        _suppressUntil = DateTime.UtcNow.AddMilliseconds(1500);
        _lastHash = clip.Hash;

        var data = new DataObject();
        if (clip.Text is not null)
        {
            data.SetText(clip.Text, TextDataFormat.UnicodeText);
        }
        else if (clip.Png is not null)
        {
            using var ms = new MemoryStream(clip.Png);
            using var image = Image.FromStream(ms);
            data.SetImage(new Bitmap(image));
            data.SetData("PNG", false, new MemoryStream(clip.Png)); // keeps transparency for apps that read PNG
        }
        Retry(() => Clipboard.SetDataObject(data, copy: true, retryTimes: 5, retryDelay: 100));
    }

    private void ReadAndRaise()
    {
        if (DateTime.UtcNow < _suppressUntil) return;

        LocalClip? clip = null;
        Retry(() => clip = Read());
        if (clip is null) return;

        var hash = clip.Hash;
        if (hash == _lastHash) return; // unchanged, or the item we just applied
        _lastHash = hash;
        Changed?.Invoke(clip);
    }

    private static LocalClip? Read()
    {
        var data = Clipboard.GetDataObject();
        if (data is null || IsPrivate(data)) return null;

        if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
        {
            var text = Clipboard.GetText(TextDataFormat.UnicodeText);
            return string.IsNullOrEmpty(text) || text.Length > MaxTextChars ? null : new LocalClip(text, null);
        }

        if (data.GetDataPresent("PNG") && data.GetData("PNG") is MemoryStream pngStream)
            return new LocalClip(null, pngStream.ToArray());

        if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
        {
            using (image)
            using (var ms = new MemoryStream())
            {
                image.Save(ms, ImageFormat.Png);
                return ms.Length > ClipLimitsBytes ? null : new LocalClip(null, ms.ToArray());
            }
        }
        return null;
    }

    private const long ClipLimitsBytes = Bridge.Core.Protocol.ClipLimits.MaxClipBytes;

    private static bool IsPrivate(IDataObject data)
    {
        if (data.GetDataPresent(ExcludeFormat) || data.GetDataPresent(ViewerIgnoreFormat)) return true;
        return IsZeroDword(data, HistoryFormat) || IsZeroDword(data, CloudFormat);
    }

    private static bool IsZeroDword(IDataObject data, string format)
    {
        if (!data.GetDataPresent(format)) return false;
        return data.GetData(format) is MemoryStream ms && ms.Length >= 4 && BitConverter.ToInt32(ms.ToArray(), 0) == 0;
    }

    /// <summary>The clipboard is a shared lock; another app may hold it for a moment.</summary>
    private static void Retry(Action action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (ExternalException ex) when (attempt < 4)
            {
                AppLog.Write("DEBUG", $"Clipboard busy, retrying: {ex.Message}");
                Thread.Sleep(50);
            }
            catch (ExternalException ex)
            {
                AppLog.Error("Clipboard unavailable", ex);
                return;
            }
        }
    }

    public void Dispose()
    {
        _debounce.Dispose();
        if (Handle != IntPtr.Zero)
        {
            RemoveClipboardFormatListener(Handle);
            DestroyHandle();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
