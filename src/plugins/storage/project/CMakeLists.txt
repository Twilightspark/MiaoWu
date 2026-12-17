add_executable(mw_project main.cpp)
target_link_libraries(mw_project PRIVATE Qt5::Core)
set_target_properties(mw_project PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_project RUNTIME DESTINATION .)
