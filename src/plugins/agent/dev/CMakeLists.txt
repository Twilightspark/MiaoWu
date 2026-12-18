add_executable(mw_agent_dev main.cpp draft_tree.cpp)
target_link_libraries(mw_agent_dev PRIVATE mw_sdk mw_dev_bundle mw_work_backup_core)
set_target_properties(mw_agent_dev PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_agent_dev RUNTIME DESTINATION .)
