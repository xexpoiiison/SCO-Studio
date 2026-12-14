// SCO Studio script limit plugin.
// A dinput8.dll that forwards DirectInput8Create to the real one and, inside GTAIV.exe only, raises the number of scripts the game
// can hold: it changes the two places that set aside room for 600 of them, in memory. GTAIV.exe on disk is never changed. It does
// nothing where the bytes are not what it expects (another version of the game). The number comes from scostudio_limit.txt, next
// to this file. Build it with build.cmd.
#include <windows.h>
#include <stdio.h>

#define IMAGE_BASE 0x400000u
static const unsigned sites[] = { 0xBDE8A5u, 0xBDE8F6u }; // "push 258h" (600), see the notes in the SCO Studio README
__declspec(dllexport) const char SCOStudioMarker[] = "SCO Studio script limit plugin";
static HMODULE real;
static FILE* logf;

typedef HRESULT (WINAPI *Create_t)(HINSTANCE, DWORD, REFIID, LPVOID*, LPUNKNOWN);

__declspec(dllexport) HRESULT WINAPI DirectInput8Create(HINSTANCE h, DWORD v, REFIID r, LPVOID* out, LPUNKNOWN u)
{
    if (!real) { char p[MAX_PATH]; GetSystemDirectoryA(p, MAX_PATH); lstrcatA(p, "\\dinput8.dll"); real = LoadLibraryA(p); }
    Create_t f = real ? (Create_t)GetProcAddress(real, "DirectInput8Create") : 0;
    return f ? f(h, v, r, out, u) : E_FAIL;
}

static void patch(int limit)
{
    BYTE* base = (BYTE*)GetModuleHandleA(NULL);
    for (int i = 0; i < 2; i++)
    {
        BYTE* at = base + (sites[i] - IMAGE_BASE);
        if (at[0] == 0x68 && *(DWORD*)(at + 1) == 600)
        {
            DWORD old; VirtualProtect(at + 1, 4, PAGE_EXECUTE_READWRITE, &old);
            *(DWORD*)(at + 1) = (DWORD)limit;
            VirtualProtect(at + 1, 4, old, &old);
            if (logf) fprintf(logf, "site %d patched to %d\n", i, limit);
        }
        else if (logf) fprintf(logf, "site %d not as expected (%02X %08X)\n", i, at[0], *(DWORD*)(at + 1));
    }
}

BOOL WINAPI DllMain(HINSTANCE h, DWORD why, LPVOID r)
{
    if (why == DLL_PROCESS_ATTACH)
    {
        char exe[MAX_PATH]; GetModuleFileNameA(NULL, exe, MAX_PATH);
        const char* name = strrchr(exe, '\\'); name = name ? name + 1 : exe;
        if (_stricmp(name, "GTAIV.exe") == 0)
        {
            char dir[MAX_PATH]; GetModuleFileNameA(h, dir, MAX_PATH); char* s = strrchr(dir, '\\'); if (s) *s = 0;
            char lp[MAX_PATH]; wsprintfA(lp, "%s\\scostudio_limit.log", dir); logf = fopen(lp, "w");
            int limit = 660; char ini[MAX_PATH]; wsprintfA(ini, "%s\\scostudio_limit.txt", dir);
            FILE* f = fopen(ini, "r"); if (f) { int v; if (fscanf(f, "%d", &v) == 1 && v >= 600 && v <= 4096) limit = v; fclose(f); }
            if (logf) fprintf(logf, "loaded in %s, base %p, limit %d\n", name, (void*)GetModuleHandleA(NULL), limit);
            patch(limit);
            if (logf) fflush(logf);
        }
    }
    return TRUE;
}
