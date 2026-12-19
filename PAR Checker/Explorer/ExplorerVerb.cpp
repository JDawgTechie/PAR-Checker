#include <windows.h>
#include <shobjidl.h>
#include <cstdint>
#include <memory>
#include <new>
#include <string>
#include <vector>

namespace
{
    constexpr CLSID ClassId = {0x39840421, 0x663b, 0x4d40, {0x92, 0xce, 0xfa, 0x21, 0x35, 0xff, 0xf8, 0x97}};
    constexpr wchar_t ClassKey[] = L"Software\\Classes\\CLSID\\{39840421-663B-4D40-92CE-FA2135FFF897}";
    volatile LONG moduleReferences = 0;

    class References
    {
        volatile LONG count = 1;
    public:
        References() { InterlockedIncrement(&moduleReferences); }
        ~References() { InterlockedDecrement(&moduleReferences); }
        ULONG Add() { return InterlockedIncrement(&count); }
        ULONG Remove() { return InterlockedDecrement(&count); }
    };

    class Handle
    {
        HANDLE value;
    public:
        explicit Handle(HANDLE handle) : value(handle) {}
        ~Handle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
        Handle(const Handle&) = delete;
        Handle& operator=(const Handle&) = delete;
        HANDLE Get() const { return value; }
    };

    HRESULT WriteSelection(IShellItemArray* selection, HANDLE file)
    {
        DWORD count = 0;
        HRESULT result = selection->GetCount(&count);
        if (FAILED(result)) return result;

        bool wrotePath = false;
        for (DWORD index = 0; index < count; ++index)
        {
            IShellItem* item = nullptr;
            if (FAILED(selection->GetItemAt(index, &item))) continue;
            PWSTR path = nullptr;
            result = item->GetDisplayName(SIGDN_FILESYSPATH, &path);
            item->Release();
            std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> name(path, CoTaskMemFree);
            if (FAILED(result) || !path || !*path) continue;

            std::wstring line(path);
            line += L'\n';
            DWORD bytes = static_cast<DWORD>(line.size() * sizeof(wchar_t));
            DWORD written = 0;
            if (!WriteFile(file, line.data(), bytes, &written, nullptr))
                return HRESULT_FROM_WIN32(GetLastError());
            if (written != bytes) return STG_E_WRITEFAULT;
            wrotePath = true;
        }
        if (!wrotePath) return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
        if (!SetFilePointerEx(file, LARGE_INTEGER{}, nullptr, FILE_BEGIN))
            return HRESULT_FROM_WIN32(GetLastError());
        return S_OK;
    }

    HRESULT StartParChecker(const wchar_t* executable, HANDLE file)
    {
        SIZE_T attributeBytes = 0;
        InitializeProcThreadAttributeList(nullptr, 1, 0, &attributeBytes);
        if (!attributeBytes) return HRESULT_FROM_WIN32(GetLastError());
        std::vector<BYTE> storage(attributeBytes);
        auto attributes = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(storage.data());
        if (!InitializeProcThreadAttributeList(attributes, 1, 0, &attributeBytes))
            return HRESULT_FROM_WIN32(GetLastError());
        std::unique_ptr<_PROC_THREAD_ATTRIBUTE_LIST, decltype(&DeleteProcThreadAttributeList)> cleanup(
            attributes, DeleteProcThreadAttributeList);
        if (!UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, &file, sizeof(file), nullptr, nullptr))
            return HRESULT_FROM_WIN32(GetLastError());

        std::wstring command = L"\"";
        command += executable;
        command += L"\" --explorer-selection ";
        command += std::to_wstring(reinterpret_cast<std::uintptr_t>(file));
        STARTUPINFOEXW startup{};
        startup.StartupInfo.cb = sizeof(startup);
        startup.lpAttributeList = attributes;
        PROCESS_INFORMATION process{};
        if (!CreateProcessW(executable, &command[0], nullptr, nullptr, TRUE, EXTENDED_STARTUPINFO_PRESENT,
                           nullptr, nullptr, &startup.StartupInfo, &process))
            return HRESULT_FROM_WIN32(GetLastError());
        CloseHandle(process.hThread);
        CloseHandle(process.hProcess);
        return S_OK;
    }

    HRESULT OpenSelection(IShellItemArray* selection)
    {
        if (!selection) return E_INVALIDARG;
        DWORD bytes = 0;
        LSTATUS status = RegGetValueW(HKEY_CURRENT_USER, ClassKey, L"Executable", RRF_RT_REG_SZ, nullptr, nullptr, &bytes);
        if (status != ERROR_SUCCESS) return HRESULT_FROM_WIN32(status);
        if (bytes < sizeof(wchar_t)) return E_INVALIDARG;
        std::vector<wchar_t> executable(bytes / sizeof(wchar_t));
        status = RegGetValueW(HKEY_CURRENT_USER, ClassKey, L"Executable", RRF_RT_REG_SZ,
                              nullptr, executable.data(), &bytes);
        if (status != ERROR_SUCCESS) return HRESULT_FROM_WIN32(status);

        std::vector<wchar_t> temp(32768);
        DWORD length = GetTempPathW(static_cast<DWORD>(temp.size()), temp.data());
        if (!length) return HRESULT_FROM_WIN32(GetLastError());
        if (length >= temp.size()) return HRESULT_FROM_WIN32(ERROR_FILENAME_EXCED_RANGE);
        GUID id{};
        HRESULT result = CoCreateGuid(&id);
        if (FAILED(result)) return result;
        wchar_t guid[39];
        if (!StringFromGUID2(id, guid, 39)) return E_FAIL;
        std::wstring filePath(temp.data(), length);
        filePath += L"PARCheckerSelection-";
        filePath += guid;
        filePath += L".tmp";

        SECURITY_ATTRIBUTES security{sizeof(security), nullptr, TRUE};
        Handle file(CreateFileW(filePath.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_DELETE, &security,
                                CREATE_NEW, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr));
        if (file.Get() == INVALID_HANDLE_VALUE) return HRESULT_FROM_WIN32(GetLastError());
        result = WriteSelection(selection, file.Get());
        return FAILED(result) ? result : StartParChecker(executable.data(), file.Get());
    }

    class ExplorerVerb final : public IExecuteCommand, public IObjectWithSelection
    {
        References refs;
        IShellItemArray* selection = nullptr;
        ~ExplorerVerb() { if (selection) selection->Release(); }
    public:
        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** result) override
        {
            if (!result) return E_POINTER;
            *result = nullptr;
            if (iid == IID_IUnknown || iid == IID_IExecuteCommand) *result = static_cast<IExecuteCommand*>(this);
            else if (iid == IID_IObjectWithSelection) *result = static_cast<IObjectWithSelection*>(this);
            if (!*result) return E_NOINTERFACE;
            AddRef();
            return S_OK;
        }
        ULONG STDMETHODCALLTYPE AddRef() override { return refs.Add(); }
        ULONG STDMETHODCALLTYPE Release() override
        {
            ULONG remaining = refs.Remove();
            if (!remaining) delete this;
            return remaining;
        }
        HRESULT STDMETHODCALLTYPE SetSelection(IShellItemArray* value) override
        {
            if (value) value->AddRef();
            if (selection) selection->Release();
            selection = value;
            return S_OK;
        }
        HRESULT STDMETHODCALLTYPE GetSelection(REFIID iid, void** result) override
        {
            if (!result) return E_POINTER;
            *result = nullptr;
            return selection ? selection->QueryInterface(iid, result) : E_FAIL;
        }
        HRESULT STDMETHODCALLTYPE SetKeyState(DWORD) override { return S_OK; }
        HRESULT STDMETHODCALLTYPE SetParameters(LPCWSTR) override { return S_OK; }
        HRESULT STDMETHODCALLTYPE SetPosition(POINT) override { return S_OK; }
        HRESULT STDMETHODCALLTYPE SetShowWindow(int) override { return S_OK; }
        HRESULT STDMETHODCALLTYPE SetNoShowUI(BOOL) override { return S_OK; }
        HRESULT STDMETHODCALLTYPE SetDirectory(LPCWSTR) override { return S_OK; }
        HRESULT STDMETHODCALLTYPE Execute() override
        {
            try { return OpenSelection(selection); }
            catch (const std::bad_alloc&) { return E_OUTOFMEMORY; }
            catch (...) { return E_FAIL; }
        }
    };

    class ExplorerFactory final : public IClassFactory
    {
        References refs;
    public:
        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** result) override
        {
            if (!result) return E_POINTER;
            *result = nullptr;
            if (iid != IID_IUnknown && iid != IID_IClassFactory) return E_NOINTERFACE;
            *result = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        ULONG STDMETHODCALLTYPE AddRef() override { return refs.Add(); }
        ULONG STDMETHODCALLTYPE Release() override
        {
            ULONG remaining = refs.Remove();
            if (!remaining) delete this;
            return remaining;
        }
        HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** result) override
        {
            if (!result) return E_POINTER;
            *result = nullptr;
            if (outer) return CLASS_E_NOAGGREGATION;
            auto verb = new (std::nothrow) ExplorerVerb();
            if (!verb) return E_OUTOFMEMORY;
            HRESULT status = verb->QueryInterface(iid, result);
            verb->Release();
            return status;
        }
        HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override
        {
            if (lock) InterlockedIncrement(&moduleReferences);
            else InterlockedDecrement(&moduleReferences);
            return S_OK;
        }
    };
}

extern "C" HRESULT WINAPI DllGetClassObject(REFCLSID clsid, REFIID iid, LPVOID* result)
{
    if (!result) return E_POINTER;
    *result = nullptr;
    if (clsid != ClassId) return CLASS_E_CLASSNOTAVAILABLE;
    auto factory = new (std::nothrow) ExplorerFactory();
    if (!factory) return E_OUTOFMEMORY;
    HRESULT status = factory->QueryInterface(iid, result);
    factory->Release();
    return status;
}

extern "C" HRESULT WINAPI DllCanUnloadNow()
{
    return InterlockedCompareExchange(&moduleReferences, 0, 0) == 0 ? S_OK : S_FALSE;
}
