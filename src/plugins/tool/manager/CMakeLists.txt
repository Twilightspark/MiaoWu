add_executable(mw_tool_manager main.cpp)
target_link_libraries(mw_tool_manager PRIVATE mw_sdk mw_session_log)
set_target_properties(mw_tool_manager PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_tool_manager RUNTIME DESTINATION .)
