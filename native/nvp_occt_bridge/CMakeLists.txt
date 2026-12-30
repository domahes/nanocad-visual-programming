cmake_minimum_required(VERSION 3.20)
project(nvp_occt_bridge VERSION 0.1.0 LANGUAGES C CXX)

if(NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "The OCCT bridge requires a 64-bit toolchain.")
endif()

# OCCT 7.8 introduced the reorganized STEP toolkit and stream exchange API.
find_package(OpenCASCADE CONFIG REQUIRED COMPONENTS
    FoundationClasses ModelingData ModelingAlgorithms Visualization ApplicationFramework DataExchange)
if(OpenCASCADE_MAJOR_VERSION LESS 7 OR
   (OpenCASCADE_MAJOR_VERSION EQUAL 7 AND OpenCASCADE_MINOR_VERSION LESS 8))
    message(FATAL_ERROR "The native spike requires OCCT >= 7.8.")
endif()
if(DEFINED OpenCASCADE_BUILD_SHARED_LIBS AND NOT OpenCASCADE_BUILD_SHARED_LIBS)
    message(FATAL_ERROR "Use a shared OCCT build; the bridge must not statically embed OCCT.")
endif()

# Normally supplied by OpenCASCADEConfig. Override only for a relocated SDK.
set(NVP_OCCT_INCLUDE_DIR "${OpenCASCADE_INCLUDE_DIR}" CACHE PATH "OCCT headers")
add_library(nvp_occt_bridge SHARED bridge.cpp)
target_compile_features(nvp_occt_bridge PRIVATE cxx_std_17)
target_compile_definitions(nvp_occt_bridge PRIVATE NVP_OCCT_BUILD)
target_include_directories(nvp_occt_bridge PUBLIC
    $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
    $<INSTALL_INTERFACE:include>)
target_include_directories(nvp_occt_bridge SYSTEM PRIVATE "${NVP_OCCT_INCLUDE_DIR}")
target_link_libraries(nvp_occt_bridge PRIVATE
    TKernel TKMath TKG2d TKG3d TKGeomBase TKBRep TKGeomAlgo TKTopAlgo
    TKPrim TKBO TKBool TKMesh TKFillet TKOffset TKXSBase TKDESTEP TKDEIGES)
set_target_properties(nvp_occt_bridge PROPERTIES
    CXX_VISIBILITY_PRESET hidden VISIBILITY_INLINES_HIDDEN YES)
if(WIN32)
    set_target_properties(nvp_occt_bridge PROPERTIES PREFIX "")
endif()

include(GNUInstallDirs)
install(TARGETS nvp_occt_bridge
    RUNTIME DESTINATION "${CMAKE_INSTALL_BINDIR}"
    LIBRARY DESTINATION "${CMAKE_INSTALL_LIBDIR}"
    ARCHIVE DESTINATION "${CMAKE_INSTALL_LIBDIR}")
install(FILES include/nvp_occt_bridge.h DESTINATION "${CMAKE_INSTALL_INCLUDEDIR}")

include(CTest)
if(BUILD_TESTING)
    # Deliberately a C consumer to verify the exported ABI, not OCCT internals.
    add_executable(nvp_occt_spike_test tests/spike_test.c)
    target_link_libraries(nvp_occt_spike_test PRIVATE nvp_occt_bridge)
    if(UNIX)
        target_link_libraries(nvp_occt_spike_test PRIVATE m)
    endif()
    target_compile_features(nvp_occt_spike_test PRIVATE c_std_11)
    add_test(NAME occt_native_spike COMMAND nvp_occt_spike_test)
    add_test(NAME occt_native_stress COMMAND nvp_occt_spike_test --stress)
    set_tests_properties(occt_native_spike occt_native_stress PROPERTIES TIMEOUT 180)
    find_package(Python3 COMPONENTS Interpreter QUIET)
    if(Python3_Interpreter_FOUND)
        add_test(NAME occt_utf8_exchange COMMAND "${Python3_EXECUTABLE}"
            "${CMAKE_CURRENT_SOURCE_DIR}/tests/utf8_exchange.py" $<TARGET_FILE:nvp_occt_bridge>)
        set_tests_properties(occt_utf8_exchange PROPERTIES TIMEOUT 60)
    endif()
endif()
