add_executable(mw_tool_echo main.cpp)
target_link_libraries(mw_tool_echo PRIVATE mw_sdk)
set_target_properties(mw_tool_echo PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_tool_echo RUNTIME DESTINATION .)
