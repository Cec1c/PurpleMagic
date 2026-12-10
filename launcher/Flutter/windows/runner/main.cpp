#include <flutter/dart_project.h>
#include <flutter/flutter_view_controller.h>
#include <windows.h>
#include <algorithm>
#include <memory>
#include <shobjidl.h>
#include <bcrypt.h>
#include <filesystem>
#include <fstream>
#include <regex>
#include <stdexcept>
#pragma comment(lib, "bcrypt.lib")

#include "flutter_window.h"
#include "utils.h"

namespace {
namespace fs = std::filesystem;
bool equal(const fs::path& part, const wchar_t* name) {
  return _wcsicmp(part.filename().c_str(), name) == 0;
}
fs::path state_root() {
  wchar_t buffer[32768] = {};
  const auto count = GetModuleFileNameW(nullptr, buffer, 32768);
  if (!count || count >= 32768) throw std::runtime_error("executable path");
  const auto app = fs::path(buffer).parent_path();
  const auto install = equal(app, L"app") ? app.parent_path() : app;
  std::wstring flavor = L"standard";
  const auto flavor_file = app / L"build-flavor.json";
  if (fs::exists(flavor_file)) {
    if (fs::file_size(flavor_file) > 1024) throw std::runtime_error("flavor size");
    std::ifstream input(flavor_file);
    const std::string text((std::istreambuf_iterator<char>(input)), std::istreambuf_iterator<char>());
    std::smatch match;
    if (!std::regex_match(text, match, std::regex(R"json(\s*\{\s*"format"\s*:\s*1\s*,\s*"flavor"\s*:\s*"(standard|anticheat)"(?:\s*,\s*(?:"(?:version|sourceRevision)"\s*:\s*"[^"\\]*"|"serverProfile"\s*:\s*"s5a[39]"))*\s*\}\s*)json")))
      throw std::runtime_error("flavor marker");
    if (match[1] == "anticheat") flavor = L"anticheat";
  } else if (fs::exists(install / L"launcher.id") || fs::exists(install / L".portable.json")) {
    throw std::runtime_error("missing flavor marker");
  }
  auto root = app;
  if (fs::exists(install / L".portable.json")) {
    const auto channel = install.parent_path();
    const auto runtime = channel.parent_path();
    const auto data = runtime.parent_path();
    const auto slot = install.filename().wstring();
    const bool valid_slot = (slot.size() == 16 || slot.size() == 64) &&
        slot.find_first_not_of(L"0123456789abcdefABCDEF") == std::wstring::npos;
    root = install != app && valid_slot && equal(channel, flavor.c_str()) &&
        equal(runtime, L"rt") && equal(data, L".purplemagic") ? data.parent_path() : install;
  } else if (fs::exists(install / L"launcher.id")) root = install;
  return (root / L".purplemagic" / L"state" / flavor).lexically_normal();
}
std::wstring mutex_name(const fs::path& state) {
  auto canonical = state.wstring();
  if (!LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_UPPERCASE, canonical.data(),
      static_cast<int>(canonical.size()), canonical.data(), static_cast<int>(canonical.size()), nullptr, nullptr, 0))
    throw std::runtime_error("canonical state path");
  BCRYPT_ALG_HANDLE algorithm = nullptr;
  if (BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) < 0)
    throw std::runtime_error("hash provider");
  unsigned char hash[32] = {};
  const auto status = BCryptHash(algorithm, nullptr, 0, reinterpret_cast<PUCHAR>(canonical.data()),
      static_cast<ULONG>(canonical.size() * sizeof(wchar_t)), hash, sizeof(hash));
  BCryptCloseAlgorithmProvider(algorithm, 0);
  if (status < 0) throw std::runtime_error("path hash");
  std::wstring name = L"Local\\PurpleMagic.UI.v2.";
  for (size_t i = 0; i < 8; ++i) { name += L"0123456789abcdef"[hash[i] >> 4]; name += L"0123456789abcdef"[hash[i] & 15]; }
  return name;
}
}  // namespace

int APIENTRY wWinMain(_In_ HINSTANCE instance, _In_opt_ HINSTANCE prev,
                      _In_ wchar_t *command_line, _In_ int show_command) {
  // The native UI must be single-instance too: a rejected second core used to
  // leave another Flutter process holding the same update directory open.
  const auto arguments = GetCommandLineArguments();
  const bool guard_check = arguments.size() == 1 && arguments[0] == "--verify-launch-guard";
  fs::path state;
  std::wstring name;
  try { state = state_root(); name = mutex_name(state); }
  catch (const std::exception&) {
    if (!guard_check) MessageBoxW(nullptr, L"无法确认登录器本地运行目录，请重新下载完整包。", L"PurpleMagic", MB_OK | MB_ICONERROR);
    return 2;
  }
  HANDLE raw_gate = CreateMutexW(nullptr, TRUE, name.c_str());
  const bool duplicate = raw_gate && GetLastError() == ERROR_ALREADY_EXISTS;
  const auto closer = [](void* value) { if (value) CloseHandle(value); };
  std::unique_ptr<void, decltype(closer)> gate(raw_gate, closer);
  bool core_running = false;
  {
    const auto path = state / L"instance.lock";
    HANDLE file = CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0,
                             nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) {
      const auto error = GetLastError();
      core_running = error != ERROR_FILE_NOT_FOUND && error != ERROR_PATH_NOT_FOUND;
    }
    else CloseHandle(file);
  }
  if (!gate || duplicate || core_running) {
    if (!guard_check) {
      const auto existing = FindWindowW(nullptr, L"PurpleMagic");
      if (existing) { ShowWindow(existing, SW_RESTORE); SetForegroundWindow(existing); }
    }
    return 2;
  }
  if (guard_check) return 0; // Headless verification, before COM/Flutter/window creation.
  // Attach to console when present (e.g., 'flutter run') or create a
  // new console when running with a debugger.
  if (!::AttachConsole(ATTACH_PARENT_PROCESS) && ::IsDebuggerPresent()) {
    CreateAndAttachConsole();
  }

  // Initialize COM, so that it is available for use in the library and/or
  // plugins.
  ::CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
  SetCurrentProcessExplicitAppUserModelID(L"PurpleMagic.Launcher");

  flutter::DartProject project(L"data");

  std::vector<std::string> command_line_arguments =
      GetCommandLineArguments();

  project.set_dart_entrypoint_arguments(std::move(command_line_arguments));

  FlutterWindow window(project);
  RECT work = {};
  SystemParametersInfo(SPI_GETWORKAREA, 0, &work, 0);
  const double scale = GetDpiForSystem() / 96.0;
  const auto available_width = static_cast<unsigned int>((work.right - work.left) / scale);
  const auto available_height = static_cast<unsigned int>((work.bottom - work.top) / scale);
  const auto width = std::min(1440u, available_width - 48u);
  const auto height = std::min(810u, available_height - 48u);
  Win32Window::Point origin((available_width - width) / 2u, (available_height - height) / 2u);
  Win32Window::Size size(width, height);
  if (!window.Create(L"PurpleMagic", origin, size)) {
    return EXIT_FAILURE;
  }
  window.SetQuitOnClose(true);

  ::MSG msg;
  while (::GetMessage(&msg, nullptr, 0, 0)) {
    ::TranslateMessage(&msg);
    ::DispatchMessage(&msg);
  }

  ::CoUninitialize();
  return EXIT_SUCCESS;
}
