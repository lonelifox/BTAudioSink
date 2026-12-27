using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using BTAudioSink.Services;

namespace BTAudioSink.Models;

/// <summary>
/// 「播放输出设备」下拉框里的一项：代表一个真实的 Windows 渲染端点，
/// 与负责蓝牙连接管理的 <see cref="OutputDeviceItem"/> 完全分开。
/// </summary>
public sealed class RenderOutputItem : INotifyPropertyChanged
{
    private bool _isCurrent;

    public RenderOutputItem(RenderOutputService.RenderOutputDevice device)
    {
        EndpointId = device.EndpointId;
        Name = device.Name;
        TypeKey = device.TypeKey;
        _isCurrent = device.IsCurrent;
    }

    public string EndpointId { get; }

    public string Name { get; private set; }

    public string TypeKey { get; private set; }

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (!SetField(ref _isCurrent, value)) return;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(DotBrushKey));
        }
    }

    public string TypeText => Loc.Get(TypeKey);

    public string StatusText => IsCurrent
        ? $"{Loc.Get("Ui.Playback.Current")} · {TypeText}"
        : TypeText;

    public string DotBrushKey => IsCurrent ? "SuccessBrush" : "TextTertiaryBrush";

    public bool Update(RenderOutputService.RenderOutputDevice device)
    {
        bool changed = TypeKey != device.TypeKey || _isCurrent != device.IsCurrent;
        TypeKey = device.TypeKey;
        Name = device.Name;
        IsCurrent = device.IsCurrent;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(TypeText));
        OnPropertyChanged(nameof(StatusText));
        return changed;
    }

    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(TypeText));
        OnPropertyChanged(nameof(StatusText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged(string? propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
