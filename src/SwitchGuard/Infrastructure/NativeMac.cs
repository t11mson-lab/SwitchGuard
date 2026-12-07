using System.Runtime.InteropServices;
using System.Text;
namespace SwitchGuard.Infrastructure;
public static class NativeMac {
    [DllImport("switchguard_native", EntryPoint = "sg_normalize_mac", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Normalize([MarshalAs(UnmanagedType.LPUTF8Str)] string input, StringBuilder output, nuint capacity);
    public static string? Parse(string input) {
        var output = new StringBuilder(18);
        return Normalize(input, output, 18) == 1 ? output.ToString() : null;
    }
}
