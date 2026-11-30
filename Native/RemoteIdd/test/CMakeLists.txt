cmake_minimum_required(VERSION 3.20)
project(osms_remoteidd_contracts LANGUAGES CXX)

enable_testing()
find_package(Threads REQUIRED)

# Only the portable contracts: no WDK, driver, provider or GPU dependencies.
foreach(contract SessionBindingTest InstanceSessionTest MonitorLayoutTest
        LoopbackAddressTest NamedTextureNameTest NamedFrameContractTest
        CaptureAdmissionTest CaptureTimingTest CommittedCaptureModeTest)
    add_executable(${contract} "${contract}.cpp")
    set_target_properties(${contract} PROPERTIES
        CXX_STANDARD 17 CXX_STANDARD_REQUIRED ON CXX_EXTENSIONS OFF)
    target_link_libraries(${contract} PRIVATE Threads::Threads)
    if(MSVC)
        target_compile_options(${contract} PRIVATE /utf-8 /W4 /WX /EHsc /UNDEBUG)
    else()
        target_compile_options(${contract} PRIVATE -Wall -Wextra -Werror -UNDEBUG)
    endif()
    add_test(NAME ${contract} COMMAND ${contract})
    set_tests_properties(${contract} PROPERTIES TIMEOUT 30)
endforeach()
