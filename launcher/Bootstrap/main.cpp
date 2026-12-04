#include <windows.h>
#include <string>

struct RunResult {
  DWORD win32 = 0;
  DWORD exit_code = 0;
  bool ok() const { return win32 == 0 && exit_code == 0; }
};
static const wchar_t* advice(DWORD code) {
  switch (code) {
    case ERROR_VIRUS_INFECTED: case ERROR_VIRUS_DELETED:
      return L"安全软件阻止或移除了文件。请查看保护历史记录，核对官方来源后重新下载完整包。";
    case ERROR_ACCESS_DENIED: return L"没有访问权限。请检查目录权限、只读属性及安全软件拦截记录。";
    case ERROR_SHARING_VIOLATION: case ERROR_LOCK_VIOLATION:
      return L"文件正被更新或安全软件扫描占用，请稍后重试。";
    case ERROR_DISK_FULL: return L"磁盘空间不足，请释放空间后重试。";
    case ERROR_ELEVATION_REQUIRED: return L"程序要求管理员权限，请检查兼容性设置并按发行说明启动。";
    case ERROR_BAD_EXE_FORMAT: return L"程序格式无效或系统架构不兼容，请重新下载匹配的完整发行包。";
    default: return L"请检查 app 文件夹和完整发行包，保留现有配置后重新检查更新。";
  }
}
static void failure(const wchar_t* stage, RunResult result) {
  std::wstring text = stage;
  if (result.win32 != 0) text += L"（Win32 " + std::to_wstring(result.win32) + L"）：" + advice(result.win32);
  else {
    wchar_t code[16] = {};
    swprintf_s(code, L"0x%08lX", result.exit_code);
    text += L"（子进程退出码 " + std::wstring(code) + L"）：恢复程序未成功，请保留现有更新数据并联系管理员。";
  }
  MessageBoxW(nullptr, text.c_str(), L"PurpleMagic", MB_OK | MB_ICONERROR);
}
// Windows CommandLineToArgvW/CRT quoting: double backslashes before a quote
// and at the end of a quoted argument (notably a drive root such as D:\).
static std::wstring quote(const std::wstring& value) {
  std::wstring result = L"\"";
  size_t slashes = 0;
  for (const auto c : value) {
    if (c == L'\\') { ++slashes; continue; }
    result.append(slashes * (c == L'"' ? 2 : 1), L'\\');
    if (c == L'"') result += L'\\';
    result += c; slashes = 0;
  }
  result.append(slashes * 2, L'\\');
  return result + L'"';
}
static RunResult run(const std::wstring& executable, const std::wstring& args,
                     const std::wstring& directory, bool wait) {
  std::wstring command = quote(executable) + L" " + args;
  STARTUPINFOW startup = {sizeof(startup)};
  PROCESS_INFORMATION child = {};
  if (!CreateProcessW(executable.c_str(), command.data(), nullptr, nullptr, FALSE,
                      wait ? CREATE_NO_WINDOW : 0, nullptr, directory.c_str(), &startup, &child))
    return {GetLastError(), 0};
  RunResult result;
  if (wait) {
    if (WaitForSingleObject(child.hProcess, INFINITE) == WAIT_FAILED) result.win32 = GetLastError();
    else if (!GetExitCodeProcess(child.hProcess, &result.exit_code)) result.win32 = GetLastError();
  }
  CloseHandle(child.hThread); CloseHandle(child.hProcess);
  return result;
}
int APIENTRY wWinMain(HINSTANCE, HINSTANCE, wchar_t*, int) {
  wchar_t buffer[32768] = {};
  if (!GetModuleFileNameW(nullptr, buffer, 32768)) { failure(L"无法定位登录器", {GetLastError(), 0}); return 1; }
  std::wstring root(buffer);
  const auto separator = root.find_last_of(L"\\/");
  root.resize(separator == 2 && root[1] == L':' ? 3 : separator);
  const auto lock = root + L"\\.launcher-install.lock";
  HANDLE gate = CreateFileW(lock.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
  if (gate == INVALID_HANDLE_VALUE) { failure(L"无法锁定登录器目录", {GetLastError(), 0}); return 2; }
  RunResult recovered;
  if (GetFileAttributesW((root + L"\\.launcher-update.json").c_str()) != INVALID_FILE_ATTRIBUTES)
    recovered = run(root + L"\\update-helper.exe", L"--recover-bundle " + quote(root), root, true);
  CloseHandle(gate);
  if (!recovered.ok()) { failure(L"更新恢复失败", recovered); return 3; }
  const auto launched = run(root + L"\\app\\DNF90.exe", L"", root + L"\\app", false);
  if (!launched.ok()) { failure(L"登录器启动失败", launched); return 3; }
  return 0;
}
