/* A three-line bridge to the Windows registry for the phone build, where the managed compiler
   removes direct calls to these functions. No C runtime, no entry point. */
__declspec(dllimport) long __stdcall RegOpenKeyExW(void *root, const unsigned short *subKey, unsigned long options, unsigned long access, void **key);
__declspec(dllimport) long __stdcall RegSetValueExW(void *key, const unsigned short *name, unsigned long reserved, unsigned long type, const unsigned char *data, unsigned long size);
__declspec(dllimport) long __stdcall RegCloseKey(void *key);

/* Sets one value under HKEY_LOCAL_MACHINE. Returns the Windows error code, 0 when written. */
__declspec(dllexport) int __stdcall ShimSetMachineValue(const unsigned short *subKey, const unsigned short *name, int type, const unsigned char *data, int size)
{
    void *key = 0;
    long result = RegOpenKeyExW((void *)(unsigned long)0x80000002u, subKey, 0, 0x0002 /* set value */, &key);
    if (result != 0) return (int)result;
    result = RegSetValueExW(key, name, 0, (unsigned long)type, data, (unsigned long)size);
    RegCloseKey(key);
    return (int)result;
}

__declspec(dllimport) unsigned long __stdcall GetFileAttributesW(const unsigned short *path);
__declspec(dllimport) unsigned long __stdcall GetLastError(void);

/* 0 when the file exists, otherwise the Windows error code (2 or 3: missing, 5: access denied). */
__declspec(dllexport) int __stdcall ShimFileMissing(const unsigned short *path)
{
    return GetFileAttributesW(path) != 0xFFFFFFFFu ? 0 : (int)GetLastError();
}

/* 0 when the key under HKEY_LOCAL_MACHINE can be opened for reading, otherwise the Windows error code. */
__declspec(dllexport) int __stdcall ShimMachineKeyMissing(const unsigned short *subKey)
{
    void *key = 0;
    long result = RegOpenKeyExW((void *)(unsigned long)0x80000002u, subKey, 0, 0x0001 /* query value */, &key);
    if (result == 0) RegCloseKey(key);
    return (int)result;
}

__declspec(dllimport) long __stdcall RegEnumValueW(void *key, unsigned long index, unsigned short *name, unsigned long *nameLength, unsigned long *reserved, unsigned long *type, unsigned char *data, unsigned long *size);

/* Reads the value at one position of a key under HKEY_LOCAL_MACHINE. Returns the Windows error code:
   0 read, 259 no more values. nameLength is in characters and size in bytes, both in and out. */
__declspec(dllexport) int __stdcall ShimEnumMachineValue(const unsigned short *subKey, int index, unsigned short *name, int *nameLength, int *type, unsigned char *data, int *size)
{
    void *key = 0;
    long result = RegOpenKeyExW((void *)(unsigned long)0x80000002u, subKey, 0, 0x0001 /* query value */, &key);
    if (result != 0) return (int)result;
    result = RegEnumValueW(key, (unsigned long)index, name, (unsigned long *)nameLength, 0, (unsigned long *)type, data, (unsigned long *)size);
    RegCloseKey(key);
    return (int)result;
}

__declspec(dllimport) long __stdcall RegEnumKeyExW(void *key, unsigned long index, unsigned short *name, unsigned long *nameLength, unsigned long *reserved, unsigned short *className, unsigned long *classLength, void *lastWrite);

/* Reads the name of the subkey at one position of a key under HKEY_LOCAL_MACHINE. Returns the Windows
   error code: 0 read, 259 no more subkeys. nameLength is in characters, in and out. */
__declspec(dllexport) int __stdcall ShimEnumMachineSubKey(const unsigned short *subKey, int index, unsigned short *name, int *nameLength)
{
    void *key = 0;
    long result = RegOpenKeyExW((void *)(unsigned long)0x80000002u, subKey, 0, 0x0008 /* enumerate subkeys */, &key);
    if (result != 0) return (int)result;
    result = RegEnumKeyExW(key, (unsigned long)index, name, (unsigned long *)nameLength, 0, 0, 0, 0);
    RegCloseKey(key);
    return (int)result;
}

typedef struct { unsigned long a; unsigned short b, c; unsigned char d[8]; } ShimGuid;
__declspec(dllimport) long __stdcall CoCreateInstance(const ShimGuid *classId, void *outer, unsigned long context, const ShimGuid *interfaceId, void **object);

/* Asks the audio service to switch an output to a new format at once, the way the desktop Sound
   settings do. stage tells which step the returned HRESULT belongs to: 1 reaching the service, 2 the switch. */
__declspec(dllexport) int __stdcall ShimApplyDeviceFormat(const unsigned short *deviceId, const unsigned char *format, const unsigned char *mixFormat, int *stage)
{
    static const ShimGuid policyClient = { 0x870af99c, 0x171d, 0x4f9e, { 0xaf, 0x0d, 0xe6, 0x3d, 0xf4, 0x0c, 0x2b, 0xc9 } };
    static const ShimGuid policyConfig = { 0xf8679f50, 0x850a, 0x41cf, { 0x9c, 0x72, 0x43, 0x0f, 0x29, 0x02, 0x90, 0xc8 } };
    typedef long (*SetDeviceFormat)(void *self, const unsigned short *deviceId, const unsigned char *format, const unsigned char *mixFormat);
    typedef unsigned long (*Release)(void *self);
    void *config = 0;
    long result;
    *stage = 1;
    result = CoCreateInstance(&policyClient, 0, 0x17 /* any server */, &policyConfig, &config);
    if (result != 0 || !config) return (int)result;
    *stage = 2;
    {
        void **methods = *(void ***)config;
        result = ((SetDeviceFormat)methods[6])(config, deviceId, format, mixFormat);
        ((Release)methods[2])(config);
    }
    return (int)result;
}
