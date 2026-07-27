cmake_minimum_required(VERSION 3.20)

project(beagleterm-sdk
    VERSION 1.0.0
    DESCRIPTION "C SDK for the BeagleTerm Terminal Socket Protocol"
    LANGUAGES C
)

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_C_EXTENSIONS OFF)

# Compiler warnings
if(CMAKE_C_COMPILER_ID MATCHES "GNU|Clang")
    add_compile_options(-Wall -Wextra -Wpedantic -Wstrict-prototypes -Wmissing-prototypes)
endif()

# Source files
set(SDK_SOURCES
    src/client.c
    src/jsonrpc.c
)

set(SDK_HEADERS
    include/beagleterm/beagleterm.h
)

# --- Static library ---
add_library(beagleterm_static STATIC ${SDK_SOURCES})
set_target_properties(beagleterm_static PROPERTIES
    OUTPUT_NAME beagleterm
    POSITION_INDEPENDENT_CODE ON
)
target_include_directories(beagleterm_static
    PUBLIC  $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
            $<INSTALL_INTERFACE:include>
    PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/src
)

# --- Shared library ---
add_library(beagleterm_shared SHARED ${SDK_SOURCES})
set_target_properties(beagleterm_shared PROPERTIES
    OUTPUT_NAME beagleterm
    VERSION ${PROJECT_VERSION}
    SOVERSION 1
)
target_include_directories(beagleterm_shared
    PUBLIC  $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
            $<INSTALL_INTERFACE:include>
    PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/src
)

# Platform-specific link dependencies
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    target_link_libraries(beagleterm_static PRIVATE pthread)
    target_link_libraries(beagleterm_shared PRIVATE pthread)
elseif(CMAKE_SYSTEM_NAME STREQUAL "Darwin")
    # macOS links pthread implicitly
elseif(WIN32)
    target_link_libraries(beagleterm_static PRIVATE ws2_32)
    target_link_libraries(beagleterm_shared PRIVATE ws2_32)
    target_compile_definitions(beagleterm_static PRIVATE _WIN32_WINNT=0x0600)
    target_compile_definitions(beagleterm_shared PRIVATE _WIN32_WINNT=0x0600)
endif()

# --- Tests ---
option(BEAGLETERM_BUILD_TESTS "Build test executables" ON)

if(BEAGLETERM_BUILD_TESTS)
    enable_testing()

    add_executable(test_jsonrpc tests/test_jsonrpc.c)
    target_link_libraries(test_jsonrpc PRIVATE beagleterm_static)
    if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
        target_link_libraries(test_jsonrpc PRIVATE pthread)
    elseif(WIN32)
        target_link_libraries(test_jsonrpc PRIVATE ws2_32)
    endif()
    add_test(NAME test_jsonrpc COMMAND test_jsonrpc)

    add_executable(test_client tests/test_client.c)
    target_link_libraries(test_client PRIVATE beagleterm_static)
    if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
        target_link_libraries(test_client PRIVATE pthread)
    elseif(WIN32)
        target_link_libraries(test_client PRIVATE ws2_32)
    endif()
    add_test(NAME test_client COMMAND test_client)
endif()

# --- Install ---
include(GNUInstallDirs)

install(TARGETS beagleterm_static beagleterm_shared
    EXPORT beagleterm-targets
    ARCHIVE DESTINATION ${CMAKE_INSTALL_LIBDIR}
    LIBRARY DESTINATION ${CMAKE_INSTALL_LIBDIR}
    RUNTIME DESTINATION ${CMAKE_INSTALL_BINDIR}
)

install(DIRECTORY include/beagleterm
    DESTINATION ${CMAKE_INSTALL_INCLUDEDIR}
)

install(EXPORT beagleterm-targets
    FILE beagleterm-config.cmake
    NAMESPACE beagleterm::
    DESTINATION ${CMAKE_INSTALL_LIBDIR}/cmake/beagleterm
)
