add_executable(mw_storage_task main.cpp)
target_link_libraries(mw_storage_task PRIVATE mw_session_log mw_sdk)
set_target_properties(mw_storage_task PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_storage_task RUNTIME DESTINATION .)
