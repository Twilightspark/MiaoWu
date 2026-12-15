add_library(mw_protocol STATIC envelope.cpp frame_decoder.cpp frame_encoder.cpp)
target_link_libraries(mw_protocol PUBLIC mw_core)
if(MSVC)
    target_compile_options(mw_protocol PRIVATE /W4 /utf-8)
else()
    target_compile_options(mw_protocol PRIVATE -Wall -Wextra -Wpedantic)
endif()

if(BUILD_TESTING)
    find_package(Qt5 5.15 CONFIG REQUIRED COMPONENTS Test)
    add_executable(test_protocol
        "${PROJECT_SOURCE_DIR}/tests/protocol/test_protocol.cpp"
        "${PROJECT_SOURCE_DIR}/tests/protocol/test_protocol.h")
    set_target_properties(test_protocol PROPERTIES AUTOMOC ON)
    target_link_libraries(test_protocol PRIVATE mw_protocol Qt5::Test)
    add_test(NAME protocol_contract COMMAND test_protocol
        -o "${PROJECT_BINARY_DIR}/test-reports/protocol_contract.txt,txt")
    set_tests_properties(protocol_contract PROPERTIES TIMEOUT 180 ENVIRONMENT "QT_QPA_PLATFORM=offscreen")
endif()
