add_executable(mw_tool_action main.cpp)
target_link_libraries(mw_tool_action PRIVATE mw_sdk)
set_target_properties(mw_tool_action PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_tool_action RUNTIME DESTINATION .)
