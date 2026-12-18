add_executable(mw_dev_scaffold main.cpp)
target_link_libraries(mw_dev_scaffold PRIVATE mw_sdk mw_dev_bundle mw_work_backup_core)
set_target_properties(mw_dev_scaffold PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_dev_scaffold RUNTIME DESTINATION .)
