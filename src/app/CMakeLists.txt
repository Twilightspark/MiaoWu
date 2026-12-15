set(MW_APP_VERSION "0.14.0")
set(MW_APP_CHANNEL "beta")

configure_file(build_info.h.in build_info.h @ONLY)
add_executable(MiaoWu main.cpp launcher.cpp)
target_include_directories(MiaoWu PRIVATE "${CMAKE_CURRENT_BINARY_DIR}")
target_link_libraries(MiaoWu PRIVATE Qt5::Core mw_update)
if(MSVC)
    target_compile_options(MiaoWu PRIVATE /W4 /utf-8)
else()
    target_compile_options(MiaoWu PRIVATE -Wall -Wextra -Wpedantic)
endif()
install(TARGETS MiaoWu RUNTIME DESTINATION .)

if(BUILD_TESTING)
    add_test(NAME launcher_cli
        COMMAND "${CMAKE_COMMAND}"
            "-DLAUNCHER=$<TARGET_FILE:MiaoWu>"
            "-DTEST_ROOT=${PROJECT_BINARY_DIR}/test-reports"
            "-DEXPECTED_VERSION=${MW_APP_VERSION} ${MW_APP_CHANNEL}"
            -P "${PROJECT_SOURCE_DIR}/cmake/VerifyLauncher.cmake")
    set_tests_properties(launcher_cli PROPERTIES TIMEOUT 180 ENVIRONMENT "QT_QPA_PLATFORM=offscreen")
    file(GENERATE OUTPUT "${PROJECT_BINARY_DIR}/launcher-version.txt"
        CONTENT "${MW_APP_VERSION} ${MW_APP_CHANNEL}\n")
endif()
