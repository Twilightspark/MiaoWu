add_library(mw_catalog STATIC catalog.cpp resolver.cpp)
target_link_libraries(mw_catalog PUBLIC mw_core)
add_library(mw_supervisor STATIC supervisor.cpp supervisor.h)
set_target_properties(mw_supervisor PROPERTIES AUTOMOC ON)
target_link_libraries(mw_supervisor PUBLIC mw_platform mw_protocol)
add_library(mw_bus_controller STATIC bus_controller.cpp bus_controller.h generation_controller.cpp generation_controller.h stateless_update.cpp)
set_target_properties(mw_bus_controller PROPERTIES AUTOMOC ON)
target_link_libraries(mw_bus_controller PUBLIC mw_supervisor mw_catalog)
add_library(mw_update STATIC update_transaction.cpp)
target_link_libraries(mw_update PUBLIC mw_platform)
target_link_libraries(mw_bus_controller PUBLIC mw_update)
add_executable(mw_kernel main.cpp profile.cpp demo.cpp demo.qrc)
set_target_properties(mw_kernel PROPERTIES AUTORCC ON)
target_link_libraries(mw_kernel PRIVATE mw_bus_controller)
install(TARGETS mw_kernel RUNTIME DESTINATION .)
set_target_properties(mw_kernel PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${PROJECT_BINARY_DIR}/bin")
add_dependencies(mw_kernel mw_system_bus)
if(TARGET mw_process_guard)
    add_dependencies(mw_kernel mw_process_guard)
endif()
if(MSVC)
    target_compile_options(mw_catalog PRIVATE /W4 /utf-8)
    target_compile_options(mw_supervisor PRIVATE /W4 /utf-8)
    target_compile_options(mw_bus_controller PRIVATE /W4 /utf-8)
    target_compile_options(mw_kernel PRIVATE /W4 /utf-8)
else()
    target_compile_options(mw_catalog PRIVATE -Wall -Wextra -Wpedantic)
    target_compile_options(mw_supervisor PRIVATE -Wall -Wextra -Wpedantic)
    target_compile_options(mw_bus_controller PRIVATE -Wall -Wextra -Wpedantic)
    target_compile_options(mw_kernel PRIVATE -Wall -Wextra -Wpedantic)
endif()

if(BUILD_TESTING)
    find_package(Qt5 5.15 CONFIG REQUIRED COMPONENTS Test)
    add_executable(test_catalog
        "${PROJECT_SOURCE_DIR}/tests/kernel/test_catalog.cpp"
        "${PROJECT_SOURCE_DIR}/tests/kernel/test_catalog.h")
    set_target_properties(test_catalog PROPERTIES AUTOMOC ON)
    target_link_libraries(test_catalog PRIVATE mw_catalog Qt5::Test)
    add_test(NAME catalog_contract COMMAND test_catalog
        -o "${PROJECT_BINARY_DIR}/test-reports/catalog_contract.txt,txt")
    set_tests_properties(catalog_contract PROPERTIES TIMEOUT 180 ENVIRONMENT "QT_QPA_PLATFORM=offscreen")

    add_executable(test_supervisor
        "${PROJECT_SOURCE_DIR}/tests/kernel/test_supervisor.cpp"
        "${PROJECT_SOURCE_DIR}/tests/kernel/test_supervisor.h")
    set_target_properties(test_supervisor PROPERTIES AUTOMOC ON)
    target_link_libraries(test_supervisor PRIVATE mw_supervisor Qt5::Test)
    add_test(NAME supervisor_contract COMMAND test_supervisor
        -o "${PROJECT_BINARY_DIR}/test-reports/supervisor_contract.txt,txt")
    set_tests_properties(supervisor_contract PROPERTIES TIMEOUT 180 ENVIRONMENT "QT_QPA_PLATFORM=offscreen")
    if(TARGET mw_process_guard)
        add_dependencies(test_supervisor mw_process_guard)
        if(WIN32)
            add_test(NAME supervisor_legacy COMMAND test_supervisor -o "${PROJECT_BINARY_DIR}/test-reports/supervisor_legacy.txt,txt")
            set_tests_properties(supervisor_legacy PROPERTIES TIMEOUT 180
                WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
                ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>;MW_TEST_BUS=$<TARGET_FILE:mw_system_bus>")
        else()
            set_property(TEST supervisor_contract APPEND PROPERTY ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
        endif()
    endif()

    add_executable(test_bus
        "${PROJECT_SOURCE_DIR}/tests/kernel/test_bus.cpp"
        "${PROJECT_SOURCE_DIR}/tests/kernel/test_bus.h")
    set_target_properties(test_bus PROPERTIES AUTOMOC ON)
    target_link_libraries(test_bus PRIVATE mw_bus_controller mw_bus_router Qt5::Test)
    add_dependencies(test_bus mw_kernel)
    add_test(NAME bus_contract COMMAND test_bus -o "${PROJECT_BINARY_DIR}/test-reports/bus_contract.txt,txt")
    set_tests_properties(bus_contract PROPERTIES TIMEOUT 180
        ENVIRONMENT "QT_QPA_PLATFORM=offscreen;MW_TEST_BUS=$<TARGET_FILE:mw_system_bus>")
    if(TARGET mw_process_guard)
        if(WIN32)
            add_test(NAME bus_legacy COMMAND test_bus -o "${PROJECT_BINARY_DIR}/test-reports/bus_legacy.txt,txt")
            set_tests_properties(bus_legacy PROPERTIES TIMEOUT 180
                WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
                ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>;MW_TEST_BUS=$<TARGET_FILE:mw_system_bus>")
        else()
            set_property(TEST bus_contract APPEND PROPERTY ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
        endif()
    endif()
    add_test(NAME bus_startup COMMAND mw_kernel --check-bus)
    set_tests_properties(bus_startup PROPERTIES TIMEOUT 30)

    add_executable(mw_budget "${PROJECT_SOURCE_DIR}/tests/kernel/budget.cpp")
    target_link_libraries(mw_budget PRIVATE mw_bus_controller mw_sdk)
    add_executable(test_sdk
        "${PROJECT_SOURCE_DIR}/tests/kernel/test_sdk.cpp"
        "${PROJECT_SOURCE_DIR}/tests/kernel/test_sdk.h")
    set_target_properties(test_sdk PROPERTIES AUTOMOC ON)
    target_link_libraries(test_sdk PRIVATE mw_bus_controller mw_sdk Qt5::Test)
    add_dependencies(test_sdk mw_kernel)
    add_test(NAME sdk_contract COMMAND test_sdk -o "${PROJECT_BINARY_DIR}/test-reports/sdk_contract.txt,txt")
    set_tests_properties(sdk_contract PROPERTIES TIMEOUT 180
        WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
        ENVIRONMENT "QT_QPA_PLATFORM=offscreen;MW_TEST_BUS=$<TARGET_FILE:mw_system_bus>")
    if(TARGET mw_process_guard)
        if(WIN32)
            add_test(NAME sdk_legacy COMMAND test_sdk -o "${PROJECT_BINARY_DIR}/test-reports/sdk_legacy.txt,txt")
            set_tests_properties(sdk_legacy PROPERTIES TIMEOUT 180
                WORKING_DIRECTORY "${PROJECT_BINARY_DIR}/test-reports"
                ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>;MW_TEST_BUS=$<TARGET_FILE:mw_system_bus>")
        else()
            set_property(TEST sdk_contract APPEND PROPERTY ENVIRONMENT "MW_TEST_GUARD=$<TARGET_FILE:mw_process_guard>")
        endif()
    endif()
endif()
