cmake_minimum_required(VERSION 3.20)
project(maple-key-overlay LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
# VC++ 런타임 재배포 패키지 없이 동작하도록 런타임을 DLL 안에 포함한다.
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded")

set(MKO_VERSION "0.0.0-dev" CACHE STRING "plugin version")
set(MKO_REPO "" CACHE STRING "GitHub owner/repo")

include(FetchContent)
FetchContent_Declare(json URL https://github.com/nlohmann/json/releases/download/v3.11.3/json.tar.xz)
FetchContent_MakeAvailable(json)

add_library(maple-key-overlay MODULE src/mko.cpp)
set_target_properties(maple-key-overlay PROPERTIES PREFIX "")
target_compile_definitions(maple-key-overlay PRIVATE
  UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX _WIN32_WINNT=0x0A00
  MKO_VERSION="${MKO_VERSION}" MKO_REPO="${MKO_REPO}")
target_compile_options(maple-key-overlay PRIVATE /utf-8 /W3 /EHsc)
target_link_libraries(maple-key-overlay PRIVATE nlohmann_json::nlohmann_json
  ws2_32 bcrypt dwmapi crypt32 user32 shell32 ole32)
