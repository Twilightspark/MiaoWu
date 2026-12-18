add_executable(mw_knowledge main.cpp)
target_link_libraries(mw_knowledge PRIVATE mw_core)
set_target_properties(mw_knowledge PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_knowledge RUNTIME DESTINATION .)

add_executable(mw_memory main.cpp)
target_compile_definitions(mw_memory PRIVATE MW_USER_PROJECT_MEMORY)
target_link_libraries(mw_memory PRIVATE mw_core)
set_target_properties(mw_memory PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_memory RUNTIME DESTINATION .)

add_executable(mw_knowledge_answer answer.cpp)
target_link_libraries(mw_knowledge_answer PRIVATE mw_sdk)
set_target_properties(mw_knowledge_answer PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_knowledge_answer RUNTIME DESTINATION .)


add_library(mw_knowledge_sources STATIC source.cpp)
target_link_libraries(mw_knowledge_sources PUBLIC mw_core)
add_executable(mw_knowledge_space space.cpp)
target_link_libraries(mw_knowledge_space PRIVATE mw_sdk mw_knowledge_sources)
set_target_properties(mw_knowledge_space PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_knowledge_space RUNTIME DESTINATION .)


add_executable(mw_ui_knowledge view.cpp)
target_link_libraries(mw_ui_knowledge PRIVATE mw_sdk Qt5::Widgets)
set_target_properties(mw_ui_knowledge PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_ui_knowledge RUNTIME DESTINATION .)
