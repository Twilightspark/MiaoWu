add_executable(mw_ui_settings main.cpp)
target_link_libraries(mw_ui_settings PRIVATE mw_workbench_state Qt5::Widgets)
set_target_properties(mw_ui_settings PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_ui_settings RUNTIME DESTINATION .)
