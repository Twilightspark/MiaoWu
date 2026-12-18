add_executable(mw_code_runner main.cpp runner.cpp)
target_link_libraries(mw_code_runner PRIVATE mw_sdk mw_checked_project_file)
set_target_properties(mw_code_runner PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_code_runner RUNTIME DESTINATION .)
