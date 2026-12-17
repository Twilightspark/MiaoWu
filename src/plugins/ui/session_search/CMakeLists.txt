add_executable(mw_ui_session_search main.cpp)
target_link_libraries(mw_ui_session_search PRIVATE mw_sdk)
set_target_properties(mw_ui_session_search PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_ui_session_search RUNTIME DESTINATION .)
