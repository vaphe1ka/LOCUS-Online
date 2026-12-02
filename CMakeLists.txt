cmake_minimum_required(VERSION 3.25)
project(LocusOnline LANGUAGES C CXX)

option(LOCUS_BUILD_TESTS "Build and test the worker protocol fixture" OFF)
include(cmake/locus_sdk.cmake)

add_library(locus_verification_job STATIC workers/verification_job.cpp)
target_link_libraries(locus_verification_job PUBLIC LOCUS::Package)
target_include_directories(locus_verification_job PUBLIC "${PROJECT_SOURCE_DIR}/workers")
add_executable(locus_worker workers/main.cpp)
target_link_libraries(locus_worker PRIVATE locus_verification_job LOCUS::Json)
set_target_properties(locus_worker locus_verification_job PROPERTIES CXX_EXTENSIONS OFF)

if(LOCUS_BUILD_TESTS)
    enable_testing()
    add_executable(locus_worker_fixture tests/worker_fixture.cpp)
    target_link_libraries(locus_worker_fixture PRIVATE LOCUS::Package)
    add_test(NAME locus_worker_protocol_v1 COMMAND "${CMAKE_COMMAND}"
        "-DWORKER=$<TARGET_FILE:locus_worker>"
        "-DFIXTURE=$<TARGET_FILE:locus_worker_fixture>"
        "-DWORK_DIR=${CMAKE_CURRENT_BINARY_DIR}/worker-protocol-test"
        -P "${PROJECT_SOURCE_DIR}/tests/worker_protocol_test.cmake")
endif()
