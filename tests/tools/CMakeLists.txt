find_package(Qt5 5.15 CONFIG REQUIRED COMPONENTS Test Widgets Network)
add_executable(test_tool test_tool.cpp)
set_target_properties(test_tool PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(test_tool PRIVATE mw_bus_controller mw_approval mw_surface Qt5::Test)
add_dependencies(test_tool mw_tool_manager mw_tool_echo mw_ui_chat mw_storage_audit mw_system_bus)
set(tool_env "QT_QPA_PLATFORM=offscreen;MW_TEST_BUS=$<TARGET_FILE:mw_system_bus>")
add_test(NAME tool_contract COMMAND test_tool -o "${PROJECT_BINARY_DIR}/test-reports/tool_contract.txt,txt")
set_tests_properties(tool_contract PROPERTIES TIMEOUT 180
    WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports" ENVIRONMENT "${tool_env}")

add_executable(verify_snapshot verify_snapshot.cpp)
set_target_properties(verify_snapshot PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_snapshot PRIVATE mw_bus_controller mw_sdk Qt5::Test)
if(WIN32)
    target_compile_definitions(verify_snapshot PRIVATE _WIN32_WINNT=0x0601)
endif()
add_dependencies(verify_snapshot mw_tool_snapshot mw_system_bus)
add_test(NAME snapshot_contract COMMAND verify_snapshot -o "${PROJECT_BINARY_DIR}/test-reports/snapshot_contract.txt,txt")
set_tests_properties(snapshot_contract PROPERTIES TIMEOUT 180
    WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")

add_executable(verify_action verify_action.cpp)
set_target_properties(verify_action PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_action PRIVATE mw_bus_controller mw_action_approval Qt5::Test)
add_dependencies(verify_action mw_tool_snapshot mw_tool_action mw_action_journal mw_ui_action_approval mw_system_bus)
add_test(NAME action_contract COMMAND verify_action -o "${PROJECT_BINARY_DIR}/test-reports/action_contract.txt,txt")
set_tests_properties(action_contract PROPERTIES TIMEOUT 180
    WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports" ENVIRONMENT "QT_QPA_PLATFORM=offscreen")
add_executable(verify_work verify_work.cpp)
set_target_properties(verify_work PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_work PRIVATE mw_bus_controller mw_action_approval Qt5::Test Qt5::Network)
add_dependencies(verify_work mw_tool_snapshot mw_tool_action mw_action_journal mw_ui_action_approval mw_system_bus
                 mw_ui_chat mw_agent_work mw_model_openai_chat mw_sse_gateway mw_storage_session mw_storage_context
                 mw_storage_task mw_project)
add_test(NAME work_contract COMMAND verify_work protocol routeChange taskViews -o "${PROJECT_BINARY_DIR}/test-reports/work_contract.txt,txt")
set_tests_properties(work_contract PROPERTIES TIMEOUT 180
    WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports" ENVIRONMENT "QT_QPA_PLATFORM=offscreen")
add_executable(verify_tasks verify_tasks.cpp)
set_target_properties(verify_tasks PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_tasks PRIVATE mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_tasks mw_storage_task mw_agent_work mw_system_bus mw_storage_session)
add_test(NAME task_contract COMMAND verify_tasks -o "${PROJECT_BINARY_DIR}/test-reports/task_contract.txt,txt")
set_tests_properties(task_contract PROPERTIES TIMEOUT 180 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")
if(TARGET mw_process_guard)
    add_dependencies(verify_snapshot mw_process_guard)
    add_dependencies(verify_action mw_process_guard)
    add_dependencies(verify_work mw_process_guard)
    add_dependencies(verify_tasks mw_process_guard)
    add_dependencies(test_tool mw_process_guard)
    if(WIN32)
        add_test(NAME tool_legacy COMMAND test_tool -o "${PROJECT_BINARY_DIR}/test-reports/tool_legacy.txt,txt")
        set_tests_properties(tool_legacy PROPERTIES TIMEOUT 180
            WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
            ENVIRONMENT "${tool_env};MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
    else()
        set_property(TEST tool_contract APPEND PROPERTY ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
    endif()
endif()


add_executable(verify_resource verify_resource.cpp)
set_target_properties(verify_resource PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_resource PRIVATE mw_bus_controller mw_sdk Qt5::Test Qt5::Widgets)
if(WIN32)
    target_compile_definitions(verify_resource PRIVATE _WIN32_WINNT=0x0601)
endif()
add_dependencies(verify_resource mw_project mw_storage_resource mw_ui_files mw_system_bus)
add_test(NAME resource_contract COMMAND verify_resource -o "${PROJECT_BINARY_DIR}/test-reports/resource_contract.txt,txt")
# Qt 5.15.2 offscreen on Windows crashes in QMessageBox::showEvent.
set_tests_properties(resource_contract PROPERTIES TIMEOUT 120
    WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
    ENVIRONMENT "QT_QPA_PLATFORM=$<IF:$<PLATFORM_ID:Windows>,windows,offscreen>")


add_executable(verify_artifact verify_artifact.cpp
    "${PROJECT_SOURCE_DIR}/src/plugins/storage/artifact/publication.cpp")
if(WIN32)
    target_compile_definitions(verify_artifact PRIVATE _WIN32_WINNT=0x0601)
endif()
set_target_properties(verify_artifact PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_artifact PRIVATE mw_bus_controller mw_sdk Qt5::Test Qt5::Widgets)
add_dependencies(verify_artifact mw_storage_artifact mw_ui_artifacts mw_system_bus)
add_test(NAME artifact_contract COMMAND verify_artifact -o "${PROJECT_BINARY_DIR}/test-reports/artifact_contract.txt,txt")
set_tests_properties(artifact_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
    ENVIRONMENT "QT_QPA_PLATFORM=$<IF:$<PLATFORM_ID:Windows>,windows,offscreen>")


add_executable(verify_knowledge verify_knowledge.cpp)
set_target_properties(verify_knowledge PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_knowledge PRIVATE mw_bus_controller mw_sdk Qt5::Test Qt5::Widgets)
add_dependencies(verify_knowledge mw_knowledge_space mw_knowledge mw_memory mw_ui_knowledge mw_system_bus)
add_test(NAME knowledge_space_contract COMMAND verify_knowledge correctionAndRestore twoLevels modelConsent viewRefresh -o "${PROJECT_BINARY_DIR}/test-reports/knowledge_space_contract.txt,txt")
set_tests_properties(knowledge_space_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
    ENVIRONMENT "QT_QPA_PLATFORM=$<IF:$<PLATFORM_ID:Windows>,windows,offscreen>")


add_executable(verify_sheet verify_sheet.cpp)
set_target_properties(verify_sheet PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_sheet PRIVATE mw_sheet_format mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_sheet mw_office_sheet mw_storage_artifact mw_system_bus)
add_test(NAME sheet_contract COMMAND verify_sheet -o "${PROJECT_BINARY_DIR}/test-reports/sheet_contract.txt,txt")
set_tests_properties(sheet_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")


add_executable(verify_document verify_document.cpp)
set_target_properties(verify_document PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_document PRIVATE mw_document_format mw_sheet_format mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_document mw_office_document mw_office_sheet mw_storage_artifact mw_system_bus)
add_test(NAME document_contract COMMAND verify_document -o "${PROJECT_BINARY_DIR}/test-reports/document_contract.txt,txt")
set_tests_properties(document_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")


add_executable(verify_slides verify_slides.cpp)
set_target_properties(verify_slides PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_slides PRIVATE mw_slides_format mw_document_format mw_sheet_format mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_slides mw_office_slides mw_office_document mw_office_sheet mw_storage_artifact mw_system_bus)
add_test(NAME slides_contract COMMAND verify_slides -o "${PROJECT_BINARY_DIR}/test-reports/slides_contract.txt,txt")
set_tests_properties(slides_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
    ENVIRONMENT "QT_QPA_PLATFORM=$<IF:$<PLATFORM_ID:Windows>,windows,offscreen>")


add_executable(verify_code verify_code.cpp)
set_target_properties(verify_code PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_code PRIVATE mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_code mw_code_workspace mw_project mw_system_bus)
add_test(NAME code_workspace_contract COMMAND verify_code searchAndCopy rejectedPaths busGrants
    -o "${PROJECT_BINARY_DIR}/test-reports/code_workspace_contract.txt,txt")
set_tests_properties(code_workspace_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")


add_executable(verify_runner verify_runner.cpp)
set_target_properties(verify_runner PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_runner PRIVATE mw_bus_controller mw_sdk Qt5::Test Qt5::Network)
add_dependencies(verify_runner mw_code_runner mw_system_bus)
add_test(NAME code_runner_contract COMMAND verify_runner unavailableByDefault
    -o "${PROJECT_BINARY_DIR}/test-reports/code_runner_contract.txt,txt")
set_tests_properties(code_runner_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")

add_executable(verify_review verify_review.cpp)
set_target_properties(verify_review PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_review PRIVATE mw_code_review_core Qt5::Test)
add_dependencies(verify_review mw_code_review)
add_test(NAME code_review_contract COMMAND verify_review mergeOriginal mergeRecovery releaseAndStale fallbackAndRecovery
    -o "${PROJECT_BINARY_DIR}/test-reports/code_review_contract.txt,txt")
set_tests_properties(code_review_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")

add_executable(verify_team verify_team.cpp)
set_target_properties(verify_team PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_team PRIVATE mw_team_policy mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_team mw_agent_team mw_system_bus)
add_test(NAME agent_team_contract COMMAND verify_team routesAndDelegation revocationAndQueue workflow durableWorkflow modelPlanning -o "${PROJECT_BINARY_DIR}/test-reports/agent_team_contract.txt,txt")
set_tests_properties(agent_team_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
    ENVIRONMENT "QT_QPA_PLATFORM=$<IF:$<PLATFORM_ID:Windows>,windows,offscreen>")
if(TARGET mw_process_guard)
    add_dependencies(verify_team mw_process_guard)
    set_property(TEST agent_team_contract APPEND PROPERTY ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
endif()

add_executable(verify_workbench verify_workbench.cpp)
set_target_properties(verify_workbench PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_workbench PRIVATE mw_workbench_state mw_session_log mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_workbench mw_ui_workbench mw_ui_settings mw_ui_chat mw_storage_context mw_system_bus)
add_test(NAME workbench_contract COMMAND verify_workbench -o "${PROJECT_BINARY_DIR}/test-reports/workbench_contract.txt,txt")
set_tests_properties(workbench_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
    ENVIRONMENT "QT_QPA_PLATFORM=$<IF:$<PLATFORM_ID:Windows>,windows,offscreen>")
if(TARGET mw_process_guard)
    add_dependencies(verify_workbench mw_process_guard)
    set_property(TEST workbench_contract APPEND PROPERTY ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
endif()

add_executable(test_workbench_shell test_workbench_shell.cpp)
set_target_properties(test_workbench_shell PROPERTIES AUTOMOC ON
    RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(test_workbench_shell PRIVATE mw_workbench_shell Qt5::Test)
add_test(NAME workbench_shell COMMAND test_workbench_shell
    -o -,txt -o "${PROJECT_BINARY_DIR}/test-reports/workbench_shell.txt,txt")
set_tests_properties(workbench_shell PROPERTIES TIMEOUT 30
    ENVIRONMENT "QT_QPA_PLATFORM=$<IF:$<PLATFORM_ID:Windows>,windows,offscreen>;TEMP=${PROJECT_BINARY_DIR}/test-reports;TMP=${PROJECT_BINARY_DIR}/test-reports;TMPDIR=${PROJECT_BINARY_DIR}/test-reports")

add_executable(verify_backup verify_backup.cpp)
set_target_properties(verify_backup PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_backup PRIVATE mw_work_backup_core mw_session_log mw_team_policy mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_backup mw_work_backup mw_storage_temporary mw_session_backup mw_project mw_system_bus)
add_test(NAME work_backup_contract COMMAND verify_backup -o "${PROJECT_BINARY_DIR}/test-reports/work_backup_contract.txt,txt")
set_tests_properties(work_backup_contract PROPERTIES TIMEOUT 120 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")
if(TARGET mw_process_guard)
    add_dependencies(verify_backup mw_process_guard)
    set_property(TEST work_backup_contract APPEND PROPERTY ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
endif()

add_executable(verify_experience verify_experience.cpp)
set_target_properties(verify_experience PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_experience PRIVATE Qt5::Core Qt5::Test)
add_dependencies(verify_experience mw_storage_experience mw_knowledge mw_knowledge_space)
add_test(NAME experience_contract COMMAND verify_experience -o "${PROJECT_BINARY_DIR}/test-reports/experience_contract.txt,txt")
set_tests_properties(experience_contract PROPERTIES TIMEOUT 90 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")

add_executable(verify_candidate verify_candidate.cpp)
set_target_properties(verify_candidate PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_candidate PRIVATE mw_policy_rules mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_candidate mw_policy_candidate mw_system_bus mw_process_guard)
add_test(NAME policy_candidate_contract COMMAND verify_candidate -o "${PROJECT_BINARY_DIR}/test-reports/policy_candidate_contract.txt,txt")
set_tests_properties(policy_candidate_contract PROPERTIES TIMEOUT 90 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
    ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")

qt5_add_resources(evaluation_fixture ../fixtures/policy/fixture.qrc)
add_executable(verify_evaluation verify_evaluation.cpp ${evaluation_fixture})
set_target_properties(verify_evaluation PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_evaluation PRIVATE mw_evaluation_core mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_evaluation mw_evaluation_runner mw_system_bus mw_process_guard)
add_test(NAME policy_evaluation_contract COMMAND verify_evaluation -o "${PROJECT_BINARY_DIR}/test-reports/policy_evaluation_contract.txt,txt")
set_tests_properties(policy_evaluation_contract PROPERTIES TIMEOUT 90 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
    ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")

add_executable(verify_selection verify_selection.cpp ${evaluation_fixture})
set_target_properties(verify_selection PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_selection PRIVATE mw_selection_store mw_work_backup_core mw_session_log mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_selection mw_policy_selection mw_session_backup mw_system_bus mw_process_guard)
add_test(NAME policy_selection_contract COMMAND verify_selection -o "${PROJECT_BINARY_DIR}/test-reports/policy_selection_contract.txt,txt")
set_tests_properties(policy_selection_contract PROPERTIES TIMEOUT 90 WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
    ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")

add_executable(verify_author verify_author.cpp)
set_target_properties(verify_author PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_author PRIVATE mw_bus_controller mw_sdk Qt5::Test)
add_dependencies(verify_author mw_agent_dev mw_system_bus mw_process_guard)

add_executable(verify_target verify_target.cpp)
set_target_properties(verify_target PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_target PRIVATE mw_desktop_target_backend Qt5::Widgets Qt5::Test)
target_include_directories(verify_target PRIVATE "${PROJECT_SOURCE_DIR}/src")
add_dependencies(verify_target mw_desktop_target)

add_executable(verify_observe verify_observe.cpp)
set_target_properties(verify_observe PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_observe PRIVATE mw_desktop_observe_backend Qt5::Widgets Qt5::Test)
add_dependencies(verify_observe mw_desktop_observe)

add_executable(verify_desktop_guard verify_desktop_guard.cpp)
set_target_properties(verify_desktop_guard PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_desktop_guard PRIVATE mw_desktop_lease Qt5::Test Qt5::Network)
add_dependencies(verify_desktop_guard mw_desktop_guard)

add_executable(verify_control verify_control.cpp)
set_target_properties(verify_control PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_control PRIVATE mw_desktop_control_backend Qt5::Widgets Qt5::Test)
add_dependencies(verify_control mw_desktop_control)

add_executable(verify_clipboard verify_clipboard.cpp)
set_target_properties(verify_clipboard PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_link_libraries(verify_clipboard PRIVATE mw_desktop_clipboard_backend Qt5::Widgets Qt5::Test)
add_dependencies(verify_clipboard mw_desktop_clipboard_read mw_desktop_clipboard_write)

add_executable(verify_headless verify_headless.cpp)
set_target_properties(verify_headless PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_include_directories(verify_headless PRIVATE "${PROJECT_SOURCE_DIR}/src/plugins")
target_link_libraries(verify_headless PRIVATE mw_headless_mailbox Qt5::Test)
add_dependencies(verify_headless mw_headless_entry)

add_executable(verify_headless_resident verify_headless_resident.cpp)
set_target_properties(verify_headless_resident PROPERTIES AUTOMOC ON RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
target_include_directories(verify_headless_resident PRIVATE "${PROJECT_SOURCE_DIR}/src/plugins")
target_link_libraries(verify_headless_resident PRIVATE mw_headless_mailbox Qt5::Test)
add_dependencies(verify_headless_resident mw_headless_entry mw_ui_headless_approval)
