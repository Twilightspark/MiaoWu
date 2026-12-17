add_executable(mw_ui_chat main.cpp task_panel.cpp)
target_link_libraries(mw_ui_chat PRIVATE mw_sdk)
set_target_properties(mw_ui_chat PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_ui_chat RUNTIME DESTINATION .)
