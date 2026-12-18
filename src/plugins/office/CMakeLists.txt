if(MINGW AND NOT ZLIB_ROOT)
    execute_process(COMMAND "${CMAKE_CXX_COMPILER}" "-print-file-name=libz.a"
        OUTPUT_VARIABLE _mw_zlib OUTPUT_STRIP_TRAILING_WHITESPACE)
    if(IS_ABSOLUTE "${_mw_zlib}" AND EXISTS "${_mw_zlib}")
        get_filename_component(_mw_zlib_directory "${_mw_zlib}" DIRECTORY)
        get_filename_component(ZLIB_ROOT "${_mw_zlib_directory}/.." REALPATH)
    endif()
endif()
find_package(ZLIB REQUIRED)
add_library(mw_office_package STATIC package.cpp)
target_link_libraries(mw_office_package PUBLIC mw_core ZLIB::ZLIB)
add_subdirectory(sheet)

add_subdirectory(document)

add_subdirectory(slides)
