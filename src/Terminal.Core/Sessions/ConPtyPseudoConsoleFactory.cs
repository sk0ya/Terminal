using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Terminal.Sessions;

internal sealed class ConPtyPseudoConsoleFactory
{
    private readonly IConPtyPseudoConsoleApi _api;

    internal ConPtyPseudoConsoleFactory(IConPtyPseudoConsoleApi api) => _api = api;

    internal void Create(short columns, short rows, ConPtyHandleOwner owner)
    {
        IntPtr inputRead = IntPtr.Zero;
        IntPtr inputWrite = IntPtr.Zero;
        IntPtr outputRead = IntPtr.Zero;
        IntPtr outputWrite = IntPtr.Zero;
        IntPtr pseudoConsole = IntPtr.Zero;

        try
        {
            (inputRead, inputWrite) = _api.CreatePipe("input");
            (outputRead, outputWrite) = _api.CreatePipe("output");
            _api.DisableInheritance(inputWrite, "input");
            _api.DisableInheritance(outputRead, "output");
            pseudoConsole = _api.CreatePseudoConsole(columns, rows, inputRead, outputWrite);

            // From here the owner closes them, whether or not it succeeds in taking them over.
            (IntPtr console, IntPtr inRead, IntPtr outWrite, IntPtr inWrite, IntPtr outRead) =
                (pseudoConsole, inputRead, outputWrite, inputWrite, outputRead);
            pseudoConsole = inputRead = inputWrite = outputRead = outputWrite = IntPtr.Zero;
            owner.AdoptPseudoConsole(
                console, inRead, outWrite, inWrite, outRead, _api.CreateOwnedPipeHandle, _api.ClosePseudoConsole, _api.CloseHandle);
        }
        finally
        {
            CloseIfPresent(inputRead);
            CloseIfPresent(inputWrite);
            CloseIfPresent(outputRead);
            CloseIfPresent(outputWrite);
            if (pseudoConsole != IntPtr.Zero)
            {
                _api.ClosePseudoConsole(pseudoConsole);
            }
        }
    }

    private void CloseIfPresent(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            _api.CloseHandle(handle);
        }
    }
}

internal interface IConPtyPseudoConsoleApi
{
    (IntPtr Read, IntPtr Write) CreatePipe(string direction);
    void DisableInheritance(IntPtr handle, string direction);
    IntPtr CreatePseudoConsole(short columns, short rows, IntPtr inputRead, IntPtr outputWrite);
    SafeFileHandle CreateOwnedPipeHandle(IntPtr handle);
    void ClosePseudoConsole(IntPtr handle);
    void CloseHandle(IntPtr handle);
}

internal sealed class WindowsConPtyPseudoConsoleApi : IConPtyPseudoConsoleApi
{
    private const uint HandleFlagInherit = 0x00000001;

    internal static WindowsConPtyPseudoConsoleApi Instance { get; } = new();

    private WindowsConPtyPseudoConsoleApi() { }

    public (IntPtr Read, IntPtr Write) CreatePipe(string direction)
    {
        var security = new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(),
            InheritHandle = true
        };
        if (!CreatePipeNative(out IntPtr read, out IntPtr write, ref security, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to create ConPTY {direction} pipe.");
        }
        return (read, write);
    }

    public void DisableInheritance(IntPtr handle, string direction)
    {
        if (!SetHandleInformation(handle, HandleFlagInherit, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to configure ConPTY {direction} pipe.");
        }
    }

    public IntPtr CreatePseudoConsole(short columns, short rows, IntPtr inputRead, IntPtr outputWrite)
    {
        int hr = ConPtyNative.Create(new ConPtyNative.Coord(columns, rows), inputRead, outputWrite, 0, out IntPtr result);
        if (hr != 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }
        return result;
    }

    public SafeFileHandle CreateOwnedPipeHandle(IntPtr handle) => new(handle, ownsHandle: true);
    public void ClosePseudoConsole(IntPtr handle) => ConPtyNative.Close(handle);
    public void CloseHandle(IntPtr handle) => _ = CloseHandleNative(handle);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "CreatePipe")]
    private static extern bool CreatePipeNative(out IntPtr read, out IntPtr write, ref SecurityAttributes attributes, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "CloseHandle")]
    private static extern bool CloseHandleNative(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] internal bool InheritHandle;
    }
}
