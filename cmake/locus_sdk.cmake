include(FetchContent)
# Set FETCHCONTENT_SOURCE_DIR_LOCUS_SDK to an absolute LOCUS checkout for local development.
FetchContent_Declare(locus_sdk
    GIT_REPOSITORY https://github.com/vaphe1ka/LOCUS.git
    GIT_TAG 438b4162a03ba2afc74cd6102611d1a32be91d37
    SOURCE_SUBDIR sdk)
FetchContent_MakeAvailable(locus_sdk)
