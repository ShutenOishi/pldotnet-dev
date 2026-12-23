cmake_minimum_required(VERSION 3.23)
project(pldotnet LANGUAGES C)

if(NOT MSVC OR NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
  message(FATAL_ERROR "Use an x64 MSVC generator (-A x64). Use PGXS on Unix.")
endif()

set(PGROOT "" CACHE PATH "Extracted EDB pgsql directory")
set(DOTNET_ROOT "$ENV{DOTNET_ROOT}" CACHE PATH "x64 .NET SDK directory")
file(GLOB packs LIST_DIRECTORIES true
  "${DOTNET_ROOT}/packs/Microsoft.NETCore.App.Host.win-x64/11.*/runtimes/win-x64/native")
if(NOT packs)
  message(FATAL_ERROR "Missing .NET 11 win-x64 host pack under ${DOTNET_ROOT}")
endif()
list(SORT packs COMPARE NATURAL ORDER DESCENDING)
list(GET packs 0 host)
message(STATUS "Using .NET host pack ${host}")

if(NOT EXISTS "${PGROOT}/lib/postgres.lib")
  message(FATAL_ERROR "Set PGROOT to the extracted pgsql directory containing lib/postgres.lib")
endif()

add_library(pldotnet MODULE
  src/pldotnet.c
  src/pldotnet_main.c
  src/pldotnet_conversions.c
  src/pldotnet_hostfxr.c
  src/pldotnet_spi.c)
target_compile_features(pldotnet PRIVATE c_std_17)
target_compile_definitions(pldotnet PRIVATE WIN32 _CRT_SECURE_NO_WARNINGS)
target_compile_options(pldotnet PRIVATE /utf-8)
target_include_directories(pldotnet PRIVATE
  "${PGROOT}/include/server/port/win32_msvc"
  "${PGROOT}/include/server/port/win32"
  "${PGROOT}/include/server"
  "${PGROOT}/include"
  "${host}")
target_link_libraries(pldotnet PRIVATE "${PGROOT}/lib/postgres.lib" "${host}/nethost.lib" ws2_32)

option(READY_TO_RUN "Publish ReadyToRun images" ON)
set(publish_flags -m:1 -c Release -r win-x64 --no-self-contained
    "-p:PublishReadyToRun=$<IF:$<BOOL:${READY_TO_RUN}>,true,false>")
add_custom_target(managed ALL
  COMMAND "${DOTNET_ROOT}/dotnet.exe" publish dotnet_src/PlDotNET.csproj
          ${publish_flags} -f net10.0 -o "${CMAKE_BINARY_DIR}/managed/net10.0"
  COMMAND "${DOTNET_ROOT}/dotnet.exe" publish dotnet_src/PlDotNET.csproj
          ${publish_flags} -f net11.0 -o "${CMAKE_BINARY_DIR}/managed/net11.0"
  WORKING_DIRECTORY "${CMAKE_SOURCE_DIR}"
  VERBATIM)

install(TARGETS pldotnet LIBRARY DESTINATION lib RUNTIME DESTINATION lib)
install(FILES "${host}/nethost.dll" DESTINATION bin)
install(FILES LICENSE NOTICE check-install.sql DESTINATION share/doc/pldotnet)
install(FILES pldotnet.control pldotnet--0.9.sql pldotnet--0.10.sql pldotnet--0.9--0.10.sql pldotnet--0.11.sql pldotnet--0.10--0.11.sql pldotnet--0.11--0.12.sql DESTINATION share/extension)
install(DIRECTORY "${CMAKE_BINARY_DIR}/managed/" DESTINATION lib/pldotnet-managed)
