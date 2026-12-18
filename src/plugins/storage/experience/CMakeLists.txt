add_executable(mw_storage_experience main.cpp)
target_link_libraries(mw_storage_experience PRIVATE mw_sdk mw_knowledge_sources)
set_target_properties(mw_storage_experience PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_storage_experience RUNTIME DESTINATION .)
