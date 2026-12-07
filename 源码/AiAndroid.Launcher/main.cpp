#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <map>
#include <string>
#include <vector>
#include <cstdio>

struct EnvironmentKeyLess {
    bool operator()(const std::wstring& left, const std::wstring& right) const {
        return CompareStringOrdinal(left.c_str(), static_cast<int>(left.size()),
            right.c_str(), static_cast<int>(right.size()), TRUE) == CSTR_LESS_THAN;
    }
};

// Quote a single argument using the CommandLineToArgvW / Microsoft CRT rules.
static std::wstring Quote(const std::wstring& value) {
    std::wstring quoted = L"\"";
    size_t slashes = 0;
    for (wchar_t ch : value) {
        if (ch == L'\\') { ++slashes; continue; }
        quoted.append(ch == L'"' ? slashes * 2 + 1 : slashes, L'\\');
        quoted += ch; slashes = 0;
    }
    quoted.append(slashes * 2, L'\\');
    return quoted + L"\"";
}

int wmain(int argc, wchar_t** argv) {
    std::vector<wchar_t> module(32768);
    DWORD length = GetModuleFileNameW(nullptr, module.data(), static_cast<DWORD>(module.size()));
    if (!length || length >= module.size()) return 2;
    std::wstring folder(module.data(), length);
    folder.resize(folder.find_last_of(L"\\/"));
    const std::wstring executable = folder + L"\\AiAndroid.Tool.exe";
    std::wstring command = Quote(executable);
    for (int i = 1; i < argc; ++i) command += L" " + Quote(argv[i]);

    // Read the raw Windows block before any managed runtime sees duplicate case variants.
    // Windows treats keys case-insensitively; keep the first value and every unrelated entry.
    std::map<std::wstring, std::wstring, EnvironmentKeyLess> entries;
    LPWCH original = GetEnvironmentStringsW();
    if (!original) return 2;
    for (const wchar_t* item = original; *item; item += wcslen(item) + 1) {
        std::wstring entry(item);
        size_t separator = entry.find(L'=', 1); // Preserve hidden drive entries, e.g. =C:.
        if (separator != std::wstring::npos)
            entries.emplace(entry.substr(0, separator), entry.substr(separator + 1));
    }
    FreeEnvironmentStringsW(original);
    std::vector<wchar_t> environment;
    for (const auto& [key, value] : entries) {
        const std::wstring entry = key + L"=" + value;
        environment.insert(environment.end(), entry.begin(), entry.end());
        environment.push_back(L'\0');
    }
    environment.push_back(L'\0');
    if (entries.empty()) environment.push_back(L'\0');

    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    startup.dwFlags = STARTF_USESTDHANDLES;
    startup.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    startup.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE);
    startup.hStdError = GetStdHandle(STD_ERROR_HANDLE);
    PROCESS_INFORMATION child{};
    DWORD flags = CREATE_UNICODE_ENVIRONMENT;
    if (GetConsoleWindow() == nullptr) flags |= CREATE_NO_WINDOW;
    if (!CreateProcessW(executable.c_str(), command.data(), nullptr, nullptr, TRUE,
        flags, environment.data(), folder.c_str(), &startup, &child)) {
        fwprintf(stderr, L"AiAndroid launcher: CreateProcess failed (%lu).\n", GetLastError());
        return 2;
    }
    CloseHandle(child.hThread);
    WaitForSingleObject(child.hProcess, INFINITE);
    DWORD exitCode = 2;
    GetExitCodeProcess(child.hProcess, &exitCode);
    CloseHandle(child.hProcess);
    return static_cast<int>(exitCode);
}
