#Requires -Version 7.2
param(
    [Parameter(Mandatory = $true)][string]$ScriptPath,
    [switch]$ForceRestricted,
    [string[]]$ScriptArgs = @()
)
$ErrorActionPreference = 'Stop'

$resolved = (Resolve-Path -LiteralPath $ScriptPath -ErrorAction Stop).Path
$isElevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if (!$isElevated -and !$ForceRestricted) {
    # Array splatting a script directly binds '-Live' etc. as positional strings.
    # Pass the argument vector to pwsh -File just like the restricted branch.
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NonInteractive -File $resolved @ScriptArgs
    exit $LASTEXITCODE
}

function Format-WindowsArg([string]$Value) {
    if ($Value.Length -gt 0 -and $Value -notmatch '[\s"]') {
        return $Value
    }
    $sb = [Text.StringBuilder]::new('"')
    $backslashes = 0
    foreach ($ch in $Value.ToCharArray()) {
        if ($ch -eq '\') {
            $backslashes++
        } elseif ($ch -eq '"') {
            [void]$sb.Append('\', $backslashes * 2 + 1)
            [void]$sb.Append('"')
            $backslashes = 0
        } else {
            if ($backslashes -gt 0) {
                [void]$sb.Append('\', $backslashes)
                $backslashes = 0
            }
            [void]$sb.Append($ch)
        }
    }
    if ($backslashes -gt 0) {
        [void]$sb.Append('\', $backslashes * 2)
    }
    [void]$sb.Append('"')
    return $sb.ToString()
}

if ($isElevated) {
    $userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    icacls $PWD.Path /grant "*${userSid}:(OI)(CI)F" /T /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed for workspace ($LASTEXITCODE)" }
    if ($env:TEMP -and (Test-Path -LiteralPath $env:TEMP)) {
        icacls $env:TEMP /grant "*${userSid}:(OI)(CI)F" /Q | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "icacls failed for TEMP ($LASTEXITCODE)" }
    }
}

if (-not ('StandardUserRunner' -as [type])) {
    $source = @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

public static class StandardUserRunner
{
    const uint SAFER_SCOPEID_USER = 2;
    const uint SAFER_LEVELID_NORMALUSER = 0x20000;
    const uint SAFER_LEVEL_OPEN = 1;
    const int TokenOwner = 4;
    const int TokenDefaultDacl = 6;
    const int TokenIntegrityLevel = 25;
    const uint SE_GROUP_INTEGRITY = 0x00000020;
    const uint GENERIC_ALL = 0x10000000;
    const uint STARTF_USESTDHANDLES = 0x00000100;
    const uint DUPLICATE_SAME_ACCESS = 0x00000002;
    const int STD_INPUT_HANDLE = -10;
    const int STD_OUTPUT_HANDLE = -11;
    const int STD_ERROR_HANDLE = -12;
    const uint INFINITE = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    struct TOKEN_MANDATORY_LABEL { public SID_AND_ATTRIBUTES Label; }

    [StructLayout(LayoutKind.Sequential)]
    struct TOKEN_OWNER { public IntPtr Owner; }

    [StructLayout(LayoutKind.Sequential)]
    struct TOKEN_DEFAULT_DACL { public IntPtr DefaultDacl; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SaferCreateLevel(uint dwScopeId, uint dwLevelId, uint OpenFlags, out IntPtr pLevelHandle, IntPtr lpReserved);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SaferComputeTokenFromLevel(IntPtr LevelHandle, IntPtr InAccessToken, out IntPtr OutAccessToken, uint dwFlags, IntPtr lpReserved);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SaferCloseLevel(IntPtr hLevelHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, IntPtr TokenInformation, int TokenInformationLength);

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessAsUser(
        IntPtr hToken, string lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DuplicateHandle(IntPtr hSourceProcessHandle, IntPtr hSourceHandle, IntPtr hTargetProcessHandle, out IntPtr lpTargetHandle, uint dwDesiredAccess, bool bInheritHandle, uint dwOptions);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    static IntPtr DupStd(int which, out bool shouldClose)
    {
        shouldClose = false;
        IntPtr h = GetStdHandle(which);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return IntPtr.Zero;
        IntPtr self = GetCurrentProcess();
        if (DuplicateHandle(self, h, self, out IntPtr dup, 0, true, DUPLICATE_SAME_ACCESS))
        {
            shouldClose = true;
            return dup;
        }
        return h;
    }

    static void SetMediumIntegrity(IntPtr token)
    {
        var mediumSid = new SecurityIdentifier("S-1-16-8192");
        byte[] sidBytes = new byte[mediumSid.BinaryLength];
        mediumSid.GetBinaryForm(sidBytes, 0);
        int headerSize = Marshal.SizeOf<TOKEN_MANDATORY_LABEL>();
        int totalSize = headerSize + sidBytes.Length;
        IntPtr buf = Marshal.AllocHGlobal(totalSize);
        try
        {
            IntPtr sidPtr = IntPtr.Add(buf, headerSize);
            Marshal.Copy(sidBytes, 0, sidPtr, sidBytes.Length);
            var tml = new TOKEN_MANDATORY_LABEL
            {
                Label = new SID_AND_ATTRIBUTES { Sid = sidPtr, Attributes = SE_GROUP_INTEGRITY }
            };
            Marshal.StructureToPtr(tml, buf, false);
            if (!SetTokenInformation(token, TokenIntegrityLevel, buf, totalSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetTokenInformation(TokenIntegrityLevel) failed");
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    static void SetOwner(IntPtr token, SecurityIdentifier userSid)
    {
        byte[] sidBytes = new byte[userSid.BinaryLength];
        userSid.GetBinaryForm(sidBytes, 0);
        int headerSize = Marshal.SizeOf<TOKEN_OWNER>();
        int totalSize = headerSize + sidBytes.Length;
        IntPtr buf = Marshal.AllocHGlobal(totalSize);
        try
        {
            IntPtr sidPtr = IntPtr.Add(buf, headerSize);
            Marshal.Copy(sidBytes, 0, sidPtr, sidBytes.Length);
            Marshal.StructureToPtr(new TOKEN_OWNER { Owner = sidPtr }, buf, false);
            if (!SetTokenInformation(token, TokenOwner, buf, totalSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetTokenInformation(TokenOwner) failed");
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    static void SetDefaultDacl(IntPtr token, SecurityIdentifier userSid)
    {
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var dacl = new RawAcl(2, 2);
        dacl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, unchecked((int)GENERIC_ALL), userSid, false, null));
        dacl.InsertAce(1, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, unchecked((int)GENERIC_ALL), systemSid, false, null));
        byte[] daclBytes = new byte[dacl.BinaryLength];
        dacl.GetBinaryForm(daclBytes, 0);
        int headerSize = Marshal.SizeOf<TOKEN_DEFAULT_DACL>();
        int totalSize = headerSize + daclBytes.Length;
        IntPtr buf = Marshal.AllocHGlobal(totalSize);
        try
        {
            IntPtr daclPtr = IntPtr.Add(buf, headerSize);
            Marshal.Copy(daclBytes, 0, daclPtr, daclBytes.Length);
            Marshal.StructureToPtr(new TOKEN_DEFAULT_DACL { DefaultDacl = daclPtr }, buf, false);
            if (!SetTokenInformation(token, TokenDefaultDacl, buf, totalSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetTokenInformation(TokenDefaultDacl) failed");
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public static int Run(string commandLine, string workingDirectory)
    {
        if (!SaferCreateLevel(SAFER_SCOPEID_USER, SAFER_LEVELID_NORMALUSER, SAFER_LEVEL_OPEN, out IntPtr level, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SaferCreateLevel failed");
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!SaferComputeTokenFromLevel(level, IntPtr.Zero, out token, 0, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SaferComputeTokenFromLevel failed");
        }
        finally
        {
            SaferCloseLevel(level);
        }

        try
        {
            SetMediumIntegrity(token);
            using var currentId = WindowsIdentity.GetCurrent();
            var userSid = currentId.User ?? throw new InvalidOperationException("Missing current user SID");
            SetOwner(token, userSid);
            SetDefaultDacl(token, userSid);

            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = null,
                dwFlags = STARTF_USESTDHANDLES
            };
            si.hStdInput = DupStd(STD_INPUT_HANDLE, out bool closeIn);
            si.hStdOutput = DupStd(STD_OUTPUT_HANDLE, out bool closeOut);
            si.hStdError = DupStd(STD_ERROR_HANDLE, out bool closeErr);
            PROCESS_INFORMATION pi;
            try
            {
                if (!CreateProcessAsUser(token, null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, true, 0, IntPtr.Zero, workingDirectory, ref si, out pi))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessAsUser failed");
            }
            finally
            {
                if (closeIn) CloseHandle(si.hStdInput);
                if (closeOut) CloseHandle(si.hStdOutput);
                if (closeErr) CloseHandle(si.hStdError);
            }
            try
            {
                WaitForSingleObject(pi.hProcess, INFINITE);
                if (!GetExitCodeProcess(pi.hProcess, out uint code))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetExitCodeProcess failed");
                return unchecked((int)code);
            }
            finally
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }
}
'@
    Add-Type -TypeDefinition $source
}

$pwshPath = (Get-Process -Id $PID).Path
$parts = [System.Collections.Generic.List[string]]::new()
$parts.Add((Format-WindowsArg $pwshPath))
$parts.Add('-NoProfile')
$parts.Add('-File')
$parts.Add((Format-WindowsArg $resolved))
foreach ($arg in $ScriptArgs) {
    $parts.Add((Format-WindowsArg $arg))
}
$cmdLine = [string]::Join(' ', $parts)

Write-Output "Running $resolved as standard user (SAFER NORMALUSER, Medium integrity)..."
$code = [StandardUserRunner]::Run($cmdLine, $PWD.Path)
exit $code
