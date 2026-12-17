add_executable(mw_storage_audit main.cpp)
target_link_libraries(mw_storage_audit PRIVATE mw_session_log mw_sdk)
set_target_properties(mw_storage_audit PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_storage_audit RUNTIME DESTINATION .)

add_executable(mw_action_journal action_journal.cpp)
target_link_libraries(mw_action_journal PRIVATE mw_session_log mw_sdk)
set_target_properties(mw_action_journal PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_action_journal RUNTIME DESTINATION .)
