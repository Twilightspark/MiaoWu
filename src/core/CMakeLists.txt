add_library(mw_core STATIC error.cpp json_value.cpp json_parser.cpp)
target_include_directories(mw_core PUBLIC "${PROJECT_SOURCE_DIR}/src")
target_link_libraries(mw_core PUBLIC Qt5::Core)

if(MSVC)
    target_compile_options(mw_core PRIVATE /W4 /utf-8)
else()
    target_compile_options(mw_core PRIVATE -Wall -Wextra -Wpedantic)
endif()

if(BUILD_TESTING)
    find_package(Qt5 5.15 CONFIG REQUIRED COMPONENTS Test)
    add_executable(test_core
        "${PROJECT_SOURCE_DIR}/tests/core/test_core.cpp"
        "${PROJECT_SOURCE_DIR}/tests/core/test_core.h")
    set_target_properties(test_core PROPERTIES AUTOMOC ON)
    target_link_libraries(test_core PRIVATE mw_core Qt5::Test)
    file(MAKE_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")
    add_test(NAME core_contract COMMAND test_core
        -o "${PROJECT_BINARY_DIR}/test-reports/core_contract.txt,txt")
    set_tests_properties(core_contract PROPERTIES TIMEOUT 180 ENVIRONMENT "QT_QPA_PLATFORM=offscreen")
endif()
