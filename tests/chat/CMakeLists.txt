find_package(Qt5 5.15 CONFIG REQUIRED COMPONENTS Test Widgets)
add_executable(test_chat test_chat.cpp)
set_target_properties(test_chat PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(test_chat PRIVATE mw_bus_controller mw_surface mw_sdk Qt5::Test)
add_dependencies(test_chat mw_agent_default mw_ui_chat mw_storage_session mw_system_bus mw_skill_local)
set(chat_env "QT_QPA_PLATFORM=offscreen;MW_TEST_BUS=$<TARGET_FILE:mw_system_bus>")
add_test(NAME chat_contract COMMAND test_chat -o "${PROJECT_BINARY_DIR}/test-reports/chat_contract.txt,txt")
set_tests_properties(chat_contract PROPERTIES TIMEOUT 180
    WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports" ENVIRONMENT "${chat_env}")
if(TARGET mw_process_guard)
    add_dependencies(test_chat mw_process_guard)
    if(WIN32)
        add_test(NAME chat_legacy COMMAND test_chat -o "${PROJECT_BINARY_DIR}/test-reports/chat_legacy.txt,txt")
        set_tests_properties(chat_legacy PROPERTIES TIMEOUT 180
            WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
            ENVIRONMENT "${chat_env};MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
    else()
        set_property(TEST chat_contract APPEND PROPERTY ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
    endif()
endif()

add_executable(c03_model_fixture c03_model_fixture.cpp)
target_link_libraries(c03_model_fixture PRIVATE mw_sdk)
set_target_properties(c03_model_fixture PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")

add_executable(c05_model_fixture c03_model_fixture.cpp)
target_compile_definitions(c05_model_fixture PRIVATE MW_C05_MODEL_FIXTURE)
target_link_libraries(c05_model_fixture PRIVATE mw_sdk)
set_target_properties(c05_model_fixture PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")

add_executable(c05_agent_fixture ../../src/plugins/agent/default/main.cpp)
target_compile_definitions(c05_agent_fixture PRIVATE MW_C05_AGENT_FIXTURE)
target_link_libraries(c05_agent_fixture PRIVATE mw_sdk)
set_target_properties(c05_agent_fixture PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")

add_executable(c05_verify c05_verify.cpp)
target_link_libraries(c05_verify PRIVATE mw_core)
set_target_properties(c05_verify PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
add_dependencies(c05_verify c05_model_fixture c05_agent_fixture)
