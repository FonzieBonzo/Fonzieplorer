using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace Fonzieplorer;

public static class AppSettings
{
    public static bool ShowHidden { get; set; }
}

public class NotifyBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public sealed class FileItem : NotifyBase
{
    public string Name { get; set; } = "";
    public string? Display { get; set; }
    public string DisplayName => Display ?? Name;
    public string FullPath { get; init; } = "";
    public bool IsDirectory { get; init; }
    public bool IsDrive { get; init; }
    public DateTime? Modified { get; init; }
    public DateTime? Created { get; init; }
    public string? SizeOverride { get; init; }
    public string TypeName { get; set; } = "";

    private long? _size;
    public long? Size { get => _size; set { _size = value; Raise(); Raise(nameof(SizeText)); } }

    private bool _sizeKnown;
    public bool SizeKnown { get => _sizeKnown; set { _sizeKnown = value; Raise(nameof(SizeText)); } }

    private ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set { _icon = value; Raise(); Raise(nameof(Thumb)); } }

    private ImageSource? _thumb;
    /// <summary>Thumbnail for the icon views; falls back to the small icon until it is loaded.</summary>
    private bool _thumbRequested;
    /// <summary>Called (once) the first time the thumbnail is needed, i.e. when the item becomes visible.</summary>
    public Action<FileItem>? ThumbRequest;
    public ImageSource? Thumb
    {
        get
        {
            if (_thumb == null && !_thumbRequested && ThumbRequest != null) { _thumbRequested = true; ThumbRequest(this); }
            return _thumb ?? _icon;
        }
        set { _thumb = value; Raise(); }
    }
    public void ResetThumb() { _thumb = null; _thumbRequested = false; Raise(nameof(Thumb)); }
    public void RearmThumb() { if (_thumb == null) _thumbRequested = false; }

    private bool _isEditing;
    public bool IsEditing { get => _isEditing; set { _isEditing = value; Raise(); } }
    private string _editName = "";
    public string EditName { get => _editName; set { _editName = value; Raise(); } }

    public string ModifiedText => Modified?.ToString("d-M-yyyy HH:mm") ?? "";
    public string CreatedText => Created?.ToString("d-M-yyyy HH:mm") ?? "";
    public string SizeText => SizeOverride ?? (Size is long s ? (IsDirectory ? (SizeKnown ? FormatBytes(s) : "") : FormatKb(s)) : "");

    public static string FormatKb(long bytes) => ((bytes + 1023) / 1024).ToString("N0") + " kB";

    public static string FormatBytes(long b)
    {
        string[] u = { "bytes", "kB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return (i == 0 ? v.ToString("0") : v.ToString("0.#")) + " " + u[i];
    }
}

/// <summary>Kolomkop met sorteerpijltje.</summary>
public sealed class ColHeader : NotifyBase
{
    public string Key { get; init; } = "";
    public string Title { get; init; } = "";
    private string _arrow = "";
    public string Arrow { get => _arrow; set { _arrow = value; Raise(); } }
}

public sealed class TabInfo : NotifyBase
{
    public ExplorerView View { get; init; } = null!;
    private string _title = "";
    public string Title { get => _title; set { _title = value; Raise(); } }
    private ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set { _icon = value; Raise(); } }
}
