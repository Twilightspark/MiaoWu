add_executable(mw_agent_default main.cpp)
target_link_libraries(mw_agent_default PRIVATE mw_sdk)
set_target_properties(mw_agent_default PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_agent_default RUNTIME DESTINATION .)
