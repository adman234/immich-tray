using System.Runtime.InteropServices;
using ImmichTray.CloudFiles;

namespace ImmichTray.Tests;

public class CallbackParamsTests
{
    /// <summary>CF_CALLBACK_PARAMETERS for a canceled download, laid out as in cfapi.h.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CancelParameters
    {
        public uint ParamSize;
        public CancelUnion Cancel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CancelUnion
    {
        public uint Flags;
        public long FileOffset;
        public long Length;
    }

    [Fact]
    public void Canceled_range_is_read_after_the_flags()
    {
        var native = new CancelParameters { ParamSize = 32, Cancel = new CancelUnion { Flags = 2, FileOffset = 65536, Length = 4096 } };
        var p = Marshal.AllocHGlobal(Marshal.SizeOf<CancelParameters>());
        try
        {
            Marshal.StructureToPtr(native, p, false);
            Assert.Equal((65536L, 4096L), Native.CallbackParams.CanceledRange(p));
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }
}
