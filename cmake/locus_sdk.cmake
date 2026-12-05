include(FetchContent)
# Set FETCHCONTENT_SOURCE_DIR_LOCUS_SDK to an absolute LOCUS checkout for local development.
FetchContent_Declare(locus_sdk
    GIT_REPOSITORY https://github.com/vaphe1ka/LOCUS.git
    GIT_TAG 59f1d2ca3bec9e7292a3759d62abf9a95837c8ec
    SOURCE_SUBDIR sdk)
FetchContent_MakeAvailable(locus_sdk)
