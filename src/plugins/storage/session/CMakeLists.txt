add_library(mw_session_log STATIC session_log.cpp session_log.h)
target_link_libraries(mw_session_log PUBLIC mw_core mw_protocol)
if(WIN32)
    target_compile_definitions(mw_session_log PRIVATE _WIN32_WINNT=0x0601)
endif()

add_executable(mw_storage_session main.cpp)
target_link_libraries(mw_storage_session PRIVATE mw_session_log mw_sdk)
set_target_properties(mw_storage_session PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_storage_session RUNTIME DESTINATION .)

if(MSVC)
    target_compile_options(mw_session_log PRIVATE /W4 /utf-8)
    target_compile_options(mw_storage_session PRIVATE /W4 /utf-8)
else()
    target_compile_options(mw_session_log PRIVATE -Wall -Wextra -Wpedantic)
    target_compile_options(mw_storage_session PRIVATE -Wall -Wextra -Wpedantic)
endif()

if(BUILD_TESTING)
    find_package(Qt5 5.15 CONFIG REQUIRED COMPONENTS Test)
    add_executable(test_session
        "${PROJECT_SOURCE_DIR}/tests/storage/test_session.cpp")
    set_target_properties(test_session PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
    target_link_libraries(test_session PRIVATE mw_session_log mw_bus_controller mw_sdk Qt5::Test)
    add_dependencies(test_session mw_storage_session mw_system_bus mw_kernel)
    add_test(NAME session_contract COMMAND test_session
        -o "${PROJECT_BINARY_DIR}/test-reports/session_contract.txt,txt")
    set_tests_properties(session_contract PROPERTIES TIMEOUT 180
        WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
        ENVIRONMENT "QT_QPA_PLATFORM=offscreen;MW_TEST_BUS=$<TARGET_FILE:mw_system_bus>")
    if(TARGET mw_process_guard)
        add_dependencies(test_session mw_process_guard)
        if(WIN32)
            add_test(NAME session_legacy COMMAND test_session
                -o "${PROJECT_BINARY_DIR}/test-reports/session_legacy.txt,txt")
            set_tests_properties(session_legacy PROPERTIES TIMEOUT 180
                WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
                ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>;MW_TEST_BUS=$<TARGET_FILE:mw_system_bus>")
        else()
            set_property(TEST session_contract APPEND PROPERTY ENVIRONMENT
                "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
        endif()
    endif()
    add_executable(test_session_resilience
        "${PROJECT_SOURCE_DIR}/tests/storage/test_session_resilience.cpp")
    set_target_properties(test_session_resilience PROPERTIES AUTOMOC ON
        RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
    target_link_libraries(test_session_resilience PRIVATE mw_session_log Qt5::Test)
    add_test(NAME session_resilience COMMAND test_session_resilience
        -o "${PROJECT_BINARY_DIR}/test-reports/session_resilience.txt,txt")
    set_tests_properties(session_resilience PROPERTIES TIMEOUT 180
        WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
        ENVIRONMENT "QT_QPA_PLATFORM=offscreen")
endif()
