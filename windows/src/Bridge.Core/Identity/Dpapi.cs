using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Bridge.Core.Identity;

/// <summary>
/// Windows DPAPI (CryptProtectData) scoped to the current user, called directly so Bridge.Core needs
/// no NuGet packages. The protected blob can only be decrypted by the same Windows user account.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class Dpapi
{
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public byte* pbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(DataBlob* pDataIn, string? szDataDescr, DataBlob* pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, DataBlob* pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(DataBlob* pDataIn, IntPtr ppszDataDescr, DataBlob* pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, DataBlob* pDataOut);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr hMem);

    public static byte[] Protect(byte[] data, byte[] entropy) => Run(data, entropy, protect: true);

    public static byte[] Unprotect(byte[] data, byte[] entropy) => Run(data, entropy, protect: false);

    private static byte[] Run(byte[] data, byte[] entropy, bool protect)
    {
        fixed (byte* pData = data)
        fixed (byte* pEntropy = entropy)
        {
            var input = new DataBlob { cbData = data.Length, pbData = pData };
            var extra = new DataBlob { cbData = entropy.Length, pbData = pEntropy };
            var output = default(DataBlob);

            bool ok = protect
                ? CryptProtectData(&input, "Bridge identity", &extra, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, &output)
                : CryptUnprotectData(&input, IntPtr.Zero, &extra, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, &output);
            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error(), protect ? "CryptProtectData failed." : "CryptUnprotectData failed.");

            try
            {
                return new ReadOnlySpan<byte>(output.pbData, output.cbData).ToArray();
            }
            finally
            {
                LocalFree((IntPtr)output.pbData);
            }
        }
    }
}
