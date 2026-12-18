add_executable(mw_storage_artifact main.cpp publication.cpp)
target_link_libraries(mw_storage_artifact PRIVATE mw_sdk)
if(WIN32)
    target_compile_definitions(mw_storage_artifact PRIVATE _WIN32_WINNT=0x0601)
endif()
set_target_properties(mw_storage_artifact PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_storage_artifact RUNTIME DESTINATION .)


add_executable(mw_ui_artifacts viewer.cpp)
target_link_libraries(mw_ui_artifacts PRIVATE Qt5::Widgets)
set_target_properties(mw_ui_artifacts PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_ui_artifacts RUNTIME DESTINATION .)
