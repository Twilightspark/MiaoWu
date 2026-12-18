add_executable(mw_ui_extension_view main.cpp)
target_link_libraries(mw_ui_extension_view PRIVATE mw_sdk)
set_target_properties(mw_ui_extension_view PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_ui_extension_view RUNTIME DESTINATION .)
