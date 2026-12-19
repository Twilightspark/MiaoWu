add_library(mw_workbench_state STATIC catalog.cpp preferences.cpp options.cpp)
target_link_libraries(mw_workbench_state PUBLIC mw_checked_project_file mw_core)

add_library(mw_workbench_font STATIC workbench_font.cpp workbench_fonts.qrc)
target_link_libraries(mw_workbench_font PUBLIC Qt5::Widgets)
target_include_directories(mw_workbench_font PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}")
set_target_properties(mw_workbench_font PROPERTIES AUTORCC ON)

add_executable(mw_ui_workbench main.cpp window.cpp)
target_link_libraries(mw_ui_workbench PRIVATE mw_workbench_state mw_workbench_font mw_sdk Qt5::Widgets)
set_target_properties(mw_ui_workbench PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_ui_workbench RUNTIME DESTINATION .)

add_library(mw_workbench_shell STATIC shell_window.cpp shell_chrome.cpp window_material.cpp
    welcome_card.cpp welcome_setup.cpp provider_chat.cpp provider_presets.qrc
    "${PROJECT_SOURCE_DIR}/assets/brand.qrc")
target_link_libraries(mw_workbench_shell PUBLIC Qt5::Widgets mw_window_backdrop mw_workbench_font mw_model_catalog)
if(WIN32)
    target_link_libraries(mw_workbench_shell PRIVATE crypt32)
endif()
target_include_directories(mw_workbench_shell PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}")
set_target_properties(mw_workbench_shell PROPERTIES AUTORCC ON)

add_executable(mw_workbench_preview WIN32 preview_main.cpp)
target_link_libraries(mw_workbench_preview PRIVATE mw_workbench_shell)
if(WIN32)
    target_sources(mw_workbench_preview PRIVATE "${PROJECT_SOURCE_DIR}/assets/windows.rc")
    target_include_directories(mw_workbench_preview PRIVATE "${PROJECT_SOURCE_DIR}/assets")
endif()
set_target_properties(mw_workbench_preview PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")

if(BUILD_TESTING)
    file(MAKE_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports")
    add_test(NAME workbench_preview_launch COMMAND mw_workbench_preview --smoke-test)
    set_tests_properties(workbench_preview_launch PROPERTIES TIMEOUT 15
        ENVIRONMENT "QT_QPA_PLATFORM=$<IF:$<PLATFORM_ID:Windows>,windows,offscreen>;TEMP=${PROJECT_BINARY_DIR}/test-reports;TMP=${PROJECT_BINARY_DIR}/test-reports;TMPDIR=${PROJECT_BINARY_DIR}/test-reports")
endif()
