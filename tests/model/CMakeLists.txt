find_package(Qt5 5.15 CONFIG REQUIRED COMPONENTS Test Network)
add_executable(test_model_discovery test_model_discovery.cpp test_model_discovery.h)
set_target_properties(test_model_discovery PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(test_model_discovery PRIVATE mw_model_catalog Qt5::Test)
add_test(NAME model_discovery COMMAND test_model_discovery
    -o "${PROJECT_BINARY_DIR}/test-reports/model_discovery.txt,txt")
set_tests_properties(model_discovery PROPERTIES TIMEOUT 30)

add_executable(test_model test_model.cpp tls_fixture.qrc
    "${PROJECT_SOURCE_DIR}/src/plugins/ui/workbench/provider_presets.qrc")
set_target_properties(test_model PROPERTIES AUTOMOC ON AUTORCC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(test_model PRIVATE mw_bus_controller mw_sdk mw_model_catalog Qt5::Test Qt5::Network)
add_dependencies(test_model mw_model_gateway mw_sse_gateway mw_model_provider mw_model_openai_chat
                 mw_model_openai_responses mw_model_anthropic_messages mw_system_bus mw_agent_default mw_storage_session)
set(model_env "MW_TEST_BUS=$<TARGET_FILE:mw_system_bus>")
add_test(NAME model_contract COMMAND test_model -o "${PROJECT_BINARY_DIR}/test-reports/model_contract.txt,txt")
set_tests_properties(model_contract PROPERTIES TIMEOUT 180
    WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports" ENVIRONMENT "${model_env}")
if(TARGET mw_process_guard)
    add_dependencies(test_model mw_process_guard)
    if(WIN32)
        add_test(NAME model_legacy COMMAND test_model -o "${PROJECT_BINARY_DIR}/test-reports/model_legacy.txt,txt")
        set_tests_properties(model_legacy PROPERTIES TIMEOUT 180
            WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
            ENVIRONMENT "${model_env};MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
    else()
        set_property(TEST model_contract APPEND PROPERTY ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
    endif()
endif()
