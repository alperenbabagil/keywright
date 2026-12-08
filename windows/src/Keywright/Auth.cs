// Asks the person at the PC to prove they are its owner: Windows Hello (fingerprint, face or
// PIN) when it is set up, else the Windows account password, checked with LogonUser. An agent
// can click buttons but can't produce either.
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Windows.Security.Credentials.UI;
using static Keywright.Native;

namespace Keywright;

static class Auth
{
    /// True when the owner verified. Call on the UI thread; hwnd parents the prompt.
    public static async Task<bool> VerifyAsync(IntPtr hwnd, string reason)
    {
        try
        {
            var avail = await UserConsentVerifier.CheckAvailabilityAsync();
            if (avail == UserConsentVerifierAvailability.Available)
            {
                var r = await UserConsentVerifierInterop.RequestVerificationForWindowAsync(hwnd, reason);
                Log.Write($"Windows Hello: {r}");
                return r == UserConsentVerificationResult.Verified;
            }
            Log.Write($"Windows Hello not available ({avail}): asking for the password");
        }
        catch (Exception e) { Log.Write("Windows Hello failed, asking for the password: " + e.Message); }
        return await Task.Run(() => PasswordPrompt(hwnd, reason));
    }

    static bool PasswordPrompt(IntPtr hwnd, string reason)
    {
        var info = new CREDUI_INFO
        {
            cbSize = Marshal.SizeOf<CREDUI_INFO>(), hwndParent = hwnd,
            pszCaptionText = "Keywright", pszMessageText = "Enter your Windows password to " + reason,
        };
        // Pre-fill the current user so only the password is asked.
        var user = Environment.UserDomainName + "\\" + Environment.UserName;
        int inSize = 0;
        CredPackAuthenticationBufferW(0, user, "", IntPtr.Zero, ref inSize);
        var inBuf = Marshal.AllocCoTaskMem(inSize);
        try
        {
            CredPackAuthenticationBufferW(0, user, "", inBuf, ref inSize);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint pkg = 0; bool save = false;
                int err = CredUIPromptForWindowsCredentialsW(ref info, attempt == 0 ? 0 : 1326 /* logon failure */, ref pkg,
                    inBuf, (uint)inSize, out var outBuf, out var outSize, ref save, CREDUIWIN_ENUMERATE_CURRENT_USER);
                if (err != 0) { Log.Write($"password prompt closed ({err})"); return false; }
                try
                {
                    var u = new StringBuilder(512); var d = new StringBuilder(512); var p = new StringBuilder(512);
                    int ul = 512, dl = 512, pl = 512;
                    if (!CredUnPackAuthenticationBufferW(0, outBuf, outSize, u, ref ul, d, ref dl, p, ref pl)) continue;
                    var name = u.ToString();
                    string? domain = d.Length > 0 ? d.ToString() : null;
                    if (domain == null && name.Contains('\\')) { var parts = name.Split('\\', 2); domain = parts[0]; name = parts[1]; }
                    if (LogonUserW(name, domain, p.ToString(), LOGON32_LOGON_INTERACTIVE, LOGON32_PROVIDER_DEFAULT, out var token))
                    {
                        try
                        {
                            // Must be this Windows user, not some other account on the PC.
                            using var who = new System.Security.Principal.WindowsIdentity(token);
                            using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
                            if (who.User != null && who.User == me.User) return true;
                            Log.Write($"password prompt: {name} is not the signed-in user");
                            return false;
                        }
                        finally { CloseHandle(token); }
                    }
                    Log.Write("password prompt: wrong password");
                }
                finally
                {
                    // Zero the buffer before freeing it: it holds the password.
                    for (int i = 0; i < outSize; i++) Marshal.WriteByte(outBuf, i, 0);
                    CoTaskMemFree(outBuf);
                }
            }
            return false;
        }
        finally { Marshal.FreeCoTaskMem(inBuf); }
    }
}
