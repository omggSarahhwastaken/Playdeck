#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <conio.h>
#include <shlobj.h>
#include <sddl.h>
#include <tlhelp32.h>

#define APP_DISPLAY_NAME    "Playdeck"
#define APP_DIR_NAME        "Playdeck"
#define APP_EXE_NAME        "Playdeck.exe"
#ifndef APP_VERSION
#define APP_VERSION         "1.0.0"
#endif
#define APP_PUBLISHER       "Sarah"
#define INSTALLER_SELF_NAME "PlaydeckSetup_x64.exe"
#define UNINSTALL_KEY       "Playdeck"

#define PAYLOAD_MAGIC       "PDCKINST"
#define PAYLOAD_MAGIC_LEN   8
#define PAYLOAD_FOOTER_LEN  16

static int g_noPause = 0;
static int g_silent = 0;

static void PauseExit(int code) {
    if (!g_noPause) {
        printf("\nPress any key to exit...\n");
        _getch();
    }
    ExitProcess(code);
}

static void Fail(const char *msg) {
    printf("\nERROR: %s\n", msg);
    PauseExit(1);
}

typedef LONG (WINAPI *RtlGetVersionFn)(PRTL_OSVERSIONINFOW);

static int WindowsMajorVersion(void) {
    HMODULE ntdll = GetModuleHandleA("ntdll.dll");
    RtlGetVersionFn pFn;
    RTL_OSVERSIONINFOW vi;
    if (!ntdll) return 0;
    pFn = (RtlGetVersionFn)GetProcAddress(ntdll, "RtlGetVersion");
    if (!pFn) return 0;
    vi.dwOSVersionInfoSize = sizeof(vi);
    if (pFn(&vi) != 0) return 0;
    return (int)vi.dwMajorVersion;
}

static int IsElevated(void) {
    BOOL elevated = FALSE;
    HANDLE hToken = NULL;
    if (OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &hToken)) {
        TOKEN_ELEVATION te;
        DWORD len = sizeof(te);
        if (GetTokenInformation(hToken, TokenElevation, &te, sizeof(te), &len))
            elevated = te.TokenIsElevated;
        CloseHandle(hToken);
    }
    return elevated ? 1 : 0;
}

static int RelaunchElevatedWait(const char *selfPath, const char *args) {
    SHELLEXECUTEINFOA sei;
    DWORD code = 1;
    memset(&sei, 0, sizeof(sei));
    sei.cbSize = sizeof(sei);
    sei.fMask = SEE_MASK_NOCLOSEPROCESS;
    sei.lpVerb = "runas";
    sei.lpFile = selfPath;
    sei.lpParameters = args;
    sei.nShow = SW_SHOWNORMAL;
    if (!ShellExecuteExA(&sei)) {
        DWORD err = GetLastError();
        if (err == ERROR_CANCELLED)
            printf("Administrator privileges are required. Setup cancelled.\n");
        else
            printf("Could not elevate (error %lu).\n", (unsigned long)err);
        return -1;
    }
    if (sei.hProcess) {
        WaitForSingleObject(sei.hProcess, INFINITE);
        if (!GetExitCodeProcess(sei.hProcess, &code))
            code = 1;
        CloseHandle(sei.hProcess);
    }
    return (int)code;
}

static void RelaunchElevated(const char *selfPath, const char *args) {
    int code = RelaunchElevatedWait(selfPath, args);
    if (code < 0)
        PauseExit(1);
    ExitProcess((UINT)code);
}

static void GetTempDir(char *out, int outLen) {
    DWORD n = GetTempPathA(outLen, out);
    if (n == 0 || n >= (DWORD)outLen) {
        strncpy(out, "C:\\Windows\\Temp\\", outLen - 1);
        out[outLen - 1] = 0;
    }
}

static void GetInstallDir(char *out, int outLen) {
    char pf[MAX_PATH] = "C:\\Program Files";
    SHGetFolderPathA(NULL, CSIDL_PROGRAM_FILES, NULL, 0, pf);
    _snprintf(out, outLen, "%s\\%s", pf, APP_DIR_NAME);
    out[outLen - 1] = 0;
}

static void SysPath(char *out, int outLen, const char *rel) {
    char sys[MAX_PATH] = "C:\\Windows\\System32";
    GetSystemDirectoryA(sys, sizeof(sys));
    _snprintf(out, outLen, "%s\\%s", sys, rel);
    out[outLen - 1] = 0;
}

static int RunHidden(const char *cmdline, DWORD timeoutMs, DWORD *exitCodeOut) {
    char buf[4096];
    STARTUPINFOA si;
    PROCESS_INFORMATION pi;
    DWORD code = 0;
    strncpy(buf, cmdline, sizeof(buf) - 1);
    buf[sizeof(buf) - 1] = 0;
    memset(&si, 0, sizeof(si));
    si.cb = sizeof(si);
    memset(&pi, 0, sizeof(pi));
    if (!CreateProcessA(NULL, buf, NULL, NULL, FALSE, CREATE_NO_WINDOW,
                        NULL, NULL, &si, &pi))
        return 0;
    if (WaitForSingleObject(pi.hProcess, timeoutMs) == WAIT_TIMEOUT)
        TerminateProcess(pi.hProcess, 1);
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    if (exitCodeOut) *exitCodeOut = code;
    return 1;
}

static int MakeAdminTempDir(char *out, int outLen) {
    char tmp[MAX_PATH];
    GUID guid;
    PSECURITY_DESCRIPTOR sd = NULL;
    SECURITY_ATTRIBUTES sa;
    int ok = 0;
    GetTempDir(tmp, sizeof(tmp));
    if (FAILED(CoCreateGuid(&guid)))
        return 0;
    _snprintf(out, outLen,
              "%spdsetup-%08lx-%04x-%04x-%02x%02x-%02x%02x%02x%02x%02x%02x",
              tmp, (unsigned long)guid.Data1, guid.Data2, guid.Data3,
              guid.Data4[0], guid.Data4[1], guid.Data4[2], guid.Data4[3],
              guid.Data4[4], guid.Data4[5], guid.Data4[6], guid.Data4[7]);
    out[outLen - 1] = 0;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorA(
            "D:P(A;;FA;;;BA)(A;;FA;;;SY)", SDDL_REVISION_1, &sd, NULL))
        return 0;
    memset(&sa, 0, sizeof(sa));
    sa.nLength = sizeof(sa);
    sa.lpSecurityDescriptor = sd;
    sa.bInheritHandle = FALSE;
    ok = CreateDirectoryA(out, &sa) ? 1 : 0;
    LocalFree(sd);
    return ok;
}

static void RemoveTree(const char *path) {
    char cmd[2048], cmdExe[MAX_PATH];
    SysPath(cmdExe, sizeof(cmdExe), "cmd.exe");
    _snprintf(cmd, sizeof(cmd), "\"%s\" /c rmdir /s /q \"%s\"", cmdExe, path);
    cmd[sizeof(cmd) - 1] = 0;
    RunHidden(cmd, 60000, NULL);
}

static int ExtractPayload(const char *selfPath, const char *destDir,
                          const char *zipOut) {
    HANDLE h, out;
    LARGE_INTEGER fsize, off;
    unsigned char footer[PAYLOAD_FOOTER_LEN];
    unsigned long long zsize = 0, left;
    DWORD rd = 0;
    char buf[65536];
    char cmd[2048], psExe[MAX_PATH];
    int ok = 1;
    DWORD rc;

    h = CreateFileA(selfPath, GENERIC_READ, FILE_SHARE_READ, NULL,
                    OPEN_EXISTING, 0, NULL);
    if (h == INVALID_HANDLE_VALUE) {
        printf("  Could not open installer file.\n");
        return 0;
    }
    GetFileSizeEx(h, &fsize);
    if (fsize.QuadPart < PAYLOAD_FOOTER_LEN) {
        printf("  Installer payload is missing.\n");
        CloseHandle(h);
        return 0;
    }
    off.QuadPart = fsize.QuadPart - PAYLOAD_FOOTER_LEN;
    SetFilePointerEx(h, off, NULL, FILE_BEGIN);
    if (!ReadFile(h, footer, PAYLOAD_FOOTER_LEN, &rd, NULL) ||
        rd != PAYLOAD_FOOTER_LEN ||
        memcmp(footer + 8, PAYLOAD_MAGIC, PAYLOAD_MAGIC_LEN) != 0) {
        printf("  Installer payload is corrupt.\n");
        CloseHandle(h);
        return 0;
    }
    memcpy(&zsize, footer, 8);
    if (zsize == 0 || zsize > (unsigned long long)(fsize.QuadPart)) {
        printf("  Installer payload size is invalid.\n");
        CloseHandle(h);
        return 0;
    }

    off.QuadPart = fsize.QuadPart - PAYLOAD_FOOTER_LEN - (LONGLONG)zsize;
    SetFilePointerEx(h, off, NULL, FILE_BEGIN);

    out = CreateFileA(zipOut, GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, 0, NULL);
    if (out == INVALID_HANDLE_VALUE) {
        printf("  Could not write temporary file.\n");
        CloseHandle(h);
        return 0;
    }
    left = zsize;
    while (left > 0) {
        DWORD want = left > sizeof(buf) ? sizeof(buf) : (DWORD)left;
        DWORD got = 0, wrote = 0;
        if (!ReadFile(h, buf, want, &got, NULL) || got == 0) { ok = 0; break; }
        if (!WriteFile(out, buf, got, &wrote, NULL) || wrote != got) { ok = 0; break; }
        left -= got;
    }
    CloseHandle(out);
    CloseHandle(h);
    if (!ok) {
        printf("  Failed to extract setup files.\n");
        return 0;
    }

    SysPath(psExe, sizeof(psExe), "WindowsPowerShell\\v1.0\\powershell.exe");
    _snprintf(cmd, sizeof(cmd),
              "\"%s\" -NoProfile -NonInteractive -Command "
              "\"Expand-Archive -LiteralPath '%s' -DestinationPath '%s' -Force\"",
              psExe, zipOut, destDir);
    cmd[sizeof(cmd) - 1] = 0;
    rc = 0;
    if (!RunHidden(cmd, 120000, &rc) || rc != 0) {
        printf("  Failed to expand setup files.\n");
        return 0;
    }
    return 1;
}

static int StrCaseEq(const char *a, const char *b) {
    while (*a && *b) {
        char ca = *a, cb = *b;
        if (ca >= 'A' && ca <= 'Z') ca += 32;
        if (cb >= 'A' && cb <= 'Z') cb += 32;
        if (ca != cb) return 0;
        a++; b++;
    }
    return *a == *b;
}

static int VerifyExtracted(const char *dir) {
    static const char *allowed[] = {
        APP_EXE_NAME, "D3DCompiler_47_cor3.dll", "PenImc_cor3.dll",
        "PresentationNative_cor3.dll", "vcruntime140_cor3.dll",
        "wpfgfx_cor3.dll", "app.ico", "WebView2Loader.dll",
    };
    char pattern[MAX_PATH];
    WIN32_FIND_DATAA fd;
    HANDLE find;
    int seenExe = 0;
    _snprintf(pattern, sizeof(pattern), "%s\\*", dir);
    pattern[sizeof(pattern) - 1] = 0;
    find = FindFirstFileA(pattern, &fd);
    if (find == INVALID_HANDLE_VALUE)
        return 0;
    do {
        int i, known = 0;
        if (strcmp(fd.cFileName, ".") == 0 || strcmp(fd.cFileName, "..") == 0)
            continue;
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
            FindClose(find);
            printf("  Unexpected folder in setup files: %s\n", fd.cFileName);
            return 0;
        }
        for (i = 0; i < (int)(sizeof(allowed) / sizeof(allowed[0])); i++) {
            if (StrCaseEq(fd.cFileName, allowed[i])) {
                known = 1;
                if (i == 0) seenExe = 1;
                break;
            }
        }
        if (!known) {
            FindClose(find);
            printf("  Unexpected file in setup files: %s\n", fd.cFileName);
            return 0;
        }
    } while (FindNextFileA(find, &fd));
    FindClose(find);
    return seenExe;
}

static int CreateShortcut(const char *target, const char *workDir,
                          const char *linkPath, const char *desc) {
    IShellLinkA *psl = NULL;
    IPersistFile *ppf = NULL;
    wchar_t wlink[MAX_PATH];
    int ok = 0;
    CoInitialize(NULL);
    if (SUCCEEDED(CoCreateInstance(&CLSID_ShellLink, NULL, CLSCTX_INPROC_SERVER,
                                   &IID_IShellLinkA, (void **)&psl))) {
        psl->lpVtbl->SetPath(psl, target);
        psl->lpVtbl->SetWorkingDirectory(psl, workDir);
        psl->lpVtbl->SetDescription(psl, desc);
        psl->lpVtbl->SetIconLocation(psl, target, 0);
        if (SUCCEEDED(psl->lpVtbl->QueryInterface(psl, &IID_IPersistFile,
                                                  (void **)&ppf))) {
            MultiByteToWideChar(CP_ACP, 0, linkPath, -1, wlink, MAX_PATH);
            if (SUCCEEDED(ppf->lpVtbl->Save(ppf, wlink, TRUE)))
                ok = 1;
            ppf->lpVtbl->Release(ppf);
        }
        psl->lpVtbl->Release(psl);
    }
    CoUninitialize();
    return ok;
}

static void WriteUninstallKey(const char *installDir, const char *selfCopy) {
    HKEY hKey;
    char sub[256];
    char uninstallStr[MAX_PATH + 16];
    char iconPath[MAX_PATH];
    DWORD dw = 1;
    _snprintf(sub, sizeof(sub),
              "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\%s",
              UNINSTALL_KEY);
    sub[sizeof(sub) - 1] = 0;
    if (RegCreateKeyExA(HKEY_LOCAL_MACHINE, sub, 0, NULL, 0,
                        KEY_WRITE, NULL, &hKey, NULL) != ERROR_SUCCESS)
        return;
    _snprintf(uninstallStr, sizeof(uninstallStr), "\"%s\" /uninstall", selfCopy);
    uninstallStr[sizeof(uninstallStr) - 1] = 0;
    _snprintf(iconPath, sizeof(iconPath), "%s\\%s", installDir, APP_EXE_NAME);
    iconPath[sizeof(iconPath) - 1] = 0;
    RegSetValueExA(hKey, "DisplayName", 0, REG_SZ,
                   (const BYTE *)APP_DISPLAY_NAME,
                   (DWORD)strlen(APP_DISPLAY_NAME) + 1);
    RegSetValueExA(hKey, "DisplayVersion", 0, REG_SZ,
                   (const BYTE *)APP_VERSION,
                   (DWORD)strlen(APP_VERSION) + 1);
    RegSetValueExA(hKey, "Publisher", 0, REG_SZ,
                   (const BYTE *)APP_PUBLISHER,
                   (DWORD)strlen(APP_PUBLISHER) + 1);
    RegSetValueExA(hKey, "InstallLocation", 0, REG_SZ,
                   (const BYTE *)installDir, (DWORD)strlen(installDir) + 1);
    RegSetValueExA(hKey, "UninstallString", 0, REG_SZ,
                   (const BYTE *)uninstallStr, (DWORD)strlen(uninstallStr) + 1);
    _snprintf(uninstallStr, sizeof(uninstallStr),
              "\"%s\" /uninstall /silent", selfCopy);
    uninstallStr[sizeof(uninstallStr) - 1] = 0;
    RegSetValueExA(hKey, "QuietUninstallString", 0, REG_SZ,
                   (const BYTE *)uninstallStr, (DWORD)strlen(uninstallStr) + 1);
    RegSetValueExA(hKey, "DisplayIcon", 0, REG_SZ,
                   (const BYTE *)iconPath, (DWORD)strlen(iconPath) + 1);
    RegSetValueExA(hKey, "NoModify", 0, REG_DWORD,
                   (const BYTE *)&dw, sizeof(dw));
    RegSetValueExA(hKey, "NoRepair", 0, REG_DWORD,
                   (const BYTE *)&dw, sizeof(dw));
    RegCloseKey(hKey);
}

static void DirNameOf(const char *path, char *out, int outLen) {
    strncpy(out, path, outLen - 1);
    out[outLen - 1] = 0;
    {
        char *p = strrchr(out, '\\');
        if (p) *p = 0;
    }
}

static void KillRunningApp(void) {
    char installDir[MAX_PATH], expected[MAX_PATH];
    HANDLE snap;
    PROCESSENTRY32 pe;
    DWORD selfPid;
    GetInstallDir(installDir, sizeof(installDir));
    _snprintf(expected, sizeof(expected), "%s\\%s", installDir, APP_EXE_NAME);
    expected[sizeof(expected) - 1] = 0;
    snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE)
        return;
    pe.dwSize = sizeof(pe);
    selfPid = GetCurrentProcessId();
    if (Process32First(snap, &pe)) {
        do {
            if (pe.th32ProcessID != selfPid && StrCaseEq(pe.szExeFile, APP_EXE_NAME)) {
                HANDLE h = OpenProcess(
                    PROCESS_TERMINATE | SYNCHRONIZE |
                        PROCESS_QUERY_LIMITED_INFORMATION,
                    FALSE, pe.th32ProcessID);
                if (h) {
                    char imagePath[MAX_PATH];
                    DWORD imageLen = sizeof(imagePath);
                    if (QueryFullProcessImageNameA(h, 0, imagePath, &imageLen) &&
                        StrCaseEq(imagePath, expected)) {
                        TerminateProcess(h, 1);
                        WaitForSingleObject(h, 5000);
                        printf("  Closed a running copy of %s (pid %lu).\n",
                               APP_EXE_NAME, (unsigned long)pe.th32ProcessID);
                    }
                    CloseHandle(h);
                }
            }
        } while (Process32Next(snap, &pe));
    }
    CloseHandle(snap);
}

static void RemoveUserData(void) {
    HKEY hKey;
    char localAppData[MAX_PATH], dataDir[MAX_PATH];
    if (RegOpenKeyExA(HKEY_CURRENT_USER,
                      "Software\\Microsoft\\Windows\\CurrentVersion\\Run",
                      0, KEY_SET_VALUE, &hKey) == ERROR_SUCCESS) {
        RegDeleteValueA(hKey, APP_DISPLAY_NAME);
        RegCloseKey(hKey);
    }
    if (SUCCEEDED(SHGetFolderPathA(NULL, CSIDL_LOCAL_APPDATA, NULL, 0,
                                   localAppData))) {
        _snprintf(dataDir, sizeof(dataDir), "%s\\%s", localAppData, APP_DIR_NAME);
        dataDir[sizeof(dataDir) - 1] = 0;
        if (GetFileAttributesA(dataDir) != INVALID_FILE_ATTRIBUTES)
            RemoveTree(dataDir);
    }
}

static void DoUninstallGo(const char *selfPath) {
    char installDir[MAX_PATH], selfDir[MAX_PATH];
    char startMenu[MAX_PATH], desktop[MAX_PATH], link[MAX_PATH];
    char sub[256];
    GetInstallDir(installDir, sizeof(installDir));
    DirNameOf(selfPath, selfDir, sizeof(selfDir));

    printf("Uninstalling %s...\n", APP_DISPLAY_NAME);
    KillRunningApp();

    if (SUCCEEDED(SHGetFolderPathA(NULL, CSIDL_COMMON_PROGRAMS, NULL, 0, startMenu))) {
        _snprintf(link, sizeof(link), "%s\\%s.lnk", startMenu, APP_DISPLAY_NAME);
        link[sizeof(link) - 1] = 0;
        DeleteFileA(link);
    }
    if (SUCCEEDED(SHGetFolderPathA(NULL, CSIDL_COMMON_DESKTOPDIRECTORY, NULL, 0, desktop))) {
        _snprintf(link, sizeof(link), "%s\\%s.lnk", desktop, APP_DISPLAY_NAME);
        link[sizeof(link) - 1] = 0;
        DeleteFileA(link);
    }

    _snprintf(sub, sizeof(sub),
              "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\%s",
              UNINSTALL_KEY);
    sub[sizeof(sub) - 1] = 0;
    RegDeleteKeyA(HKEY_LOCAL_MACHINE, sub);

    if (!StrCaseEq(selfDir, installDir)) {
        RemoveTree(installDir);
    } else {
        printf("  (running from the install folder; files left in place)\n");
    }

    RemoveUserData();
    printf("Done.\n");

    MoveFileExA(selfPath, NULL, MOVEFILE_DELAY_UNTIL_REBOOT);
    ExitProcess(0);
}

static void DoUninstall(const char *selfPath) {
    char installDir[MAX_PATH], selfDir[MAX_PATH];
    char stageDir[MAX_PATH], tmpCopy[MAX_PATH], cmd[2048];
    DWORD rc = 1;
    if (!IsElevated()) {
        int code = RelaunchElevatedWait(selfPath, "/uninstall");
        if (code < 0)
            PauseExit(1);
        if (code == 0)
            RemoveUserData();
        ExitProcess((UINT)code);
    }
    GetInstallDir(installDir, sizeof(installDir));
    DirNameOf(selfPath, selfDir, sizeof(selfDir));
    if (StrCaseEq(selfDir, installDir)) {
        if (!MakeAdminTempDir(stageDir, sizeof(stageDir)))
            Fail("Could not stage the uninstaller.");
        _snprintf(tmpCopy, sizeof(tmpCopy), "%s\\PlaydeckUninstall.exe", stageDir);
        tmpCopy[sizeof(tmpCopy) - 1] = 0;
        if (!CopyFileA(selfPath, tmpCopy, FALSE))
            Fail("Could not stage the uninstaller.");
        _snprintf(cmd, sizeof(cmd), "\"%s\" /uninstall-go", tmpCopy);
        cmd[sizeof(cmd) - 1] = 0;
        if (!RunHidden(cmd, INFINITE, &rc))
            rc = 1;
        DeleteFileA(tmpCopy);
        RemoveDirectoryA(stageDir);
        ExitProcess(rc);
    }
    g_noPause = 1;
    DoUninstallGo(selfPath);
}

static int LaunchUnelevated(const char *target, const char *workDir) {
    HWND shell = GetShellWindow();
    DWORD pid = 0;
    HANDLE hProc = NULL, hToken = NULL, hDup = NULL;
    wchar_t wTarget[MAX_PATH], wWork[MAX_PATH], wCmd[MAX_PATH + 4];
    STARTUPINFOW si;
    PROCESS_INFORMATION pi;
    int ok = 0;
    if (!shell)
        return 0;
    GetWindowThreadProcessId(shell, &pid);
    if (!pid)
        return 0;
    hProc = OpenProcess(PROCESS_QUERY_INFORMATION, FALSE, pid);
    if (!hProc)
        return 0;
    if (OpenProcessToken(hProc, TOKEN_DUPLICATE, &hToken) &&
        DuplicateTokenEx(hToken, MAXIMUM_ALLOWED, NULL,
                         SecurityImpersonation, TokenPrimary, &hDup)) {
        MultiByteToWideChar(CP_ACP, 0, target, -1, wTarget, MAX_PATH);
        MultiByteToWideChar(CP_ACP, 0, workDir, -1, wWork, MAX_PATH);
        _snwprintf(wCmd, sizeof(wCmd) / sizeof(wCmd[0]), L"\"%s\"", wTarget);
        wCmd[sizeof(wCmd) / sizeof(wCmd[0]) - 1] = 0;
        memset(&si, 0, sizeof(si));
        si.cb = sizeof(si);
        si.lpDesktop = L"winsta0\\default";
        memset(&pi, 0, sizeof(pi));
        if (CreateProcessWithTokenW(hDup, 0, wTarget, wCmd, 0, NULL, wWork,
                                    &si, &pi)) {
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            ok = 1;
        }
    }
    if (hDup) CloseHandle(hDup);
    if (hToken) CloseHandle(hToken);
    CloseHandle(hProc);
    return ok;
}

static void DoInstall(const char *selfPath) {
    char stageDir[MAX_PATH];
    char appDir[MAX_PATH], zipPath[MAX_PATH];
    char installDir[MAX_PATH];
    char cmd[4096], selfCopy[MAX_PATH], robocopyExe[MAX_PATH];
    char startMenu[MAX_PATH], desktop[MAX_PATH], link[MAX_PATH], target[MAX_PATH];
    DWORD rc;

    SetConsoleTitleA(APP_DISPLAY_NAME " Setup");
    printf("==============================================================\n");
    printf("  %s Setup\n", APP_DISPLAY_NAME);
    printf("==============================================================\n\n");

    if (WindowsMajorVersion() < 10)
        Fail("Windows 10 or later is required.");

    if (!IsElevated()) {
        printf("Requesting administrator privileges...\n\n");
        RelaunchElevated(selfPath, g_silent ? "/silent" : NULL);
    }

    GetInstallDir(installDir, sizeof(installDir));

    printf("[1/2] Extracting application files...\n");
    if (!MakeAdminTempDir(stageDir, sizeof(stageDir)))
        Fail("Could not create a temporary folder.");
    _snprintf(appDir, sizeof(appDir), "%s\\app", stageDir);
    appDir[sizeof(appDir) - 1] = 0;
    _snprintf(zipPath, sizeof(zipPath), "%s\\payload.zip", stageDir);
    zipPath[sizeof(zipPath) - 1] = 0;
    if (!ExtractPayload(selfPath, appDir, zipPath)) {
        RemoveTree(stageDir);
        Fail("Could not extract the application files.");
    }
    if (!VerifyExtracted(appDir)) {
        RemoveTree(stageDir);
        Fail("Setup files are incomplete or unexpected.");
    }
    printf("  Done.\n\n");

    printf("[2/2] Installing to %s...\n", installDir);
    KillRunningApp();

    {
        char selfDir[MAX_PATH];
        DirNameOf(selfPath, selfDir, sizeof(selfDir));
        if (!StrCaseEq(selfDir, installDir))
            RemoveTree(installDir);
    }
    CreateDirectoryA(installDir, NULL);
    SysPath(robocopyExe, sizeof(robocopyExe), "robocopy.exe");
    _snprintf(cmd, sizeof(cmd),
              "\"%s\" \"%s\" \"%s\" /E /NFL /NDL /NJH /NJS /NC /NS /R:2 /W:2 /XF *.pdb",
              robocopyExe, appDir, installDir);
    cmd[sizeof(cmd) - 1] = 0;
    rc = 0;
    if (!RunHidden(cmd, 300000, &rc) || rc >= 8) {
        printf("  File copy failed (robocopy code %lu).\n", (unsigned long)rc);
        RemoveTree(stageDir);
        Fail("Could not copy the application files.");
    }

    _snprintf(selfCopy, sizeof(selfCopy), "%s\\%s", installDir, INSTALLER_SELF_NAME);
    selfCopy[sizeof(selfCopy) - 1] = 0;
    CopyFileA(selfPath, selfCopy, FALSE);

    _snprintf(target, sizeof(target), "%s\\%s", installDir, APP_EXE_NAME);
    target[sizeof(target) - 1] = 0;
    if (GetFileAttributesA(target) == INVALID_FILE_ATTRIBUTES) {
        RemoveTree(stageDir);
        Fail("Install did not finish (application not found).");
    }
    if (SUCCEEDED(SHGetFolderPathA(NULL, CSIDL_COMMON_PROGRAMS, NULL, 0, startMenu))) {
        _snprintf(link, sizeof(link), "%s\\%s.lnk", startMenu, APP_DISPLAY_NAME);
        link[sizeof(link) - 1] = 0;
        if (CreateShortcut(target, installDir, link, APP_DISPLAY_NAME))
            printf("  Start Menu shortcut created.\n");
    }
    if (SUCCEEDED(SHGetFolderPathA(NULL, CSIDL_COMMON_DESKTOPDIRECTORY, NULL, 0, desktop))) {
        _snprintf(link, sizeof(link), "%s\\%s.lnk", desktop, APP_DISPLAY_NAME);
        link[sizeof(link) - 1] = 0;
        if (CreateShortcut(target, installDir, link, APP_DISPLAY_NAME))
            printf("  Desktop shortcut created.\n");
    }

    WriteUninstallKey(installDir, selfCopy);
    printf("  Registered in Add/Remove Programs.\n\n");

    RemoveTree(stageDir);

    printf("==============================================================\n");
    printf("  %s installed successfully!\n", APP_DISPLAY_NAME);
    printf("  Installed to: %s\n", installDir);
    printf("==============================================================\n");

    if (!g_silent) {
        printf("  Launching %s...\n", APP_DISPLAY_NAME);
        if (!LaunchUnelevated(target, installDir))
            printf("  Open %s from the Start Menu.\n", APP_DISPLAY_NAME);
    }
    PauseExit(0);
}

int main(int argc, char **argv) {
    char selfPath[MAX_PATH];
    GetModuleFileNameA(NULL, selfPath, sizeof(selfPath));

    {
        char lower[MAX_PATH];
        strncpy(lower, selfPath, sizeof(lower) - 1);
        lower[sizeof(lower) - 1] = 0;
        for (char *p = lower; *p; p++)
            if (*p >= 'A' && *p <= 'Z') *p += 32;
        if (strstr(lower, "_update") != NULL)
            g_noPause = 1;
    }
    for (int i = 1; i < argc; i++) {
        if (_stricmp(argv[i], "/silent") == 0 ||
            _stricmp(argv[i], "-silent") == 0 ||
            _stricmp(argv[i], "/quiet") == 0 ||
            _stricmp(argv[i], "-quiet") == 0) {
            g_silent = 1;
            g_noPause = 1;
        }
    }
    if (argc > 1 && (strcmp(argv[1], "/uninstall") == 0 ||
                     strcmp(argv[1], "-uninstall") == 0)) {
        DoUninstall(selfPath);
        return 0;
    }
    if (argc > 1 && strcmp(argv[1], "/uninstall-go") == 0) {
        if (!IsElevated())
            RelaunchElevated(selfPath, "/uninstall-go");
        g_noPause = 1;
        DoUninstallGo(selfPath);
        return 0;
    }
    DoInstall(selfPath);
    return 0;
}
