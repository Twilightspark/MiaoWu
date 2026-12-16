add_executable(mw_model_provider main.cpp)
target_link_libraries(mw_model_provider PRIVATE mw_sdk)
set_target_properties(mw_model_provider PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_model_provider RUNTIME DESTINATION .)
