add_executable(mw_code_workspace main.cpp workspace.cpp)
target_link_libraries(mw_code_workspace PRIVATE mw_sdk mw_checked_project_file)
set_target_properties(mw_code_workspace PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_code_workspace RUNTIME DESTINATION .)

add_subdirectory(runner)
add_subdirectory(review)
