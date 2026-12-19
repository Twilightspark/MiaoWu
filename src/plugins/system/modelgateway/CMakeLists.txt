find_package(Qt5 5.15 CONFIG REQUIRED COMPONENTS Network)
add_library(mw_model_catalog STATIC model_catalog.cpp catalog_cache.cpp model_discovery.qrc)
set_target_properties(mw_model_catalog PROPERTIES AUTORCC ON)
target_link_libraries(mw_model_catalog PUBLIC mw_core Qt5::Network)

add_executable(mw_model_gateway main.cpp)
target_link_libraries(mw_model_gateway PRIVATE mw_sdk Qt5::Network)
set_target_properties(mw_model_gateway PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_model_gateway RUNTIME DESTINATION .)

add_executable(mw_sse_gateway sse_gateway.cpp)
target_link_libraries(mw_sse_gateway PRIVATE mw_sdk Qt5::Network)
set_target_properties(mw_sse_gateway PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
install(TARGETS mw_sse_gateway RUNTIME DESTINATION .)
