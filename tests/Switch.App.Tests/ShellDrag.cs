using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Switch.App.Tests;

/// <summary>
/// Drags files onto a window the way Explorer does, through the drop target the window registered with
/// Windows. This covers the whole path without moving the real mouse.
/// </summary>
internal sealed unsafe partial class ShellDrag : IDisposable
{
    private readonly nint _target;
    private readonly nint _data;
    private readonly DataObject _dataObject;
    private readonly uint _allowed;

    public ShellDrag(Window window, DataObject data, DragDropEffects allowed = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link)
    {
        _target = GetProp(new WindowInteropHelper(window).Handle, "OleDropTargetInterface");
        Assert.NotEqual(0, _target);
        _dataObject = data;
        _data = Marshal.GetComInterfaceForObject<DataObject, ComDataObject>(data);
        _allowed = (uint)allowed;
    }

    public static DataObject Files(params string[] paths)
    {
        var list = new System.Collections.Specialized.StringCollection();
        list.AddRange(paths);
        var data = new DataObject();
        data.SetFileDropList(list);
        return data;
    }

    public DragDropEffects Enter(Point screen)
    {
        var effect = _allowed;
        var call = (delegate* unmanaged[Stdcall]<nint, nint, uint, long, uint*, int>)Method(3);
        Marshal.ThrowExceptionForHR(call(_target, _data, 1, Pack(screen), &effect));
        return (DragDropEffects)effect;
    }

    public DragDropEffects Over(Point screen)
    {
        var effect = _allowed;
        var call = (delegate* unmanaged[Stdcall]<nint, uint, long, uint*, int>)Method(4);
        Marshal.ThrowExceptionForHR(call(_target, 1, Pack(screen), &effect));
        return (DragDropEffects)effect;
    }

    public void Leave()
    {
        var call = (delegate* unmanaged[Stdcall]<nint, int>)Method(5);
        Marshal.ThrowExceptionForHR(call(_target));
    }

    public DragDropEffects Drop(Point screen)
    {
        var effect = _allowed;
        var call = (delegate* unmanaged[Stdcall]<nint, nint, uint, long, uint*, int>)Method(6);
        Marshal.ThrowExceptionForHR(call(_target, _data, 0, Pack(screen), &effect));
        return (DragDropEffects)effect;
    }

    public void Dispose()
    {
        Marshal.Release(_data);
        GC.KeepAlive(_dataObject);
    }

    private static long Pack(Point p) => (long)(int)p.Y << 32 | (uint)(int)p.X;

    [LibraryImport("user32.dll", EntryPoint = "GetPropW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetProp(nint window, string name);

    private nint Method(int slot) => (*(nint**)_target)[slot];
}
