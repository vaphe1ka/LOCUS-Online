include(FetchContent)
# Set FETCHCONTENT_SOURCE_DIR_LOCUS_SDK to an absolute LOCUS checkout for local development.
FetchContent_Declare(locus_sdk
    GIT_REPOSITORY https://github.com/vaphe1ka/LOCUS.git
    GIT_TAG dee28e27397cf47cc09a4fb06c27401fe6545f24
    SOURCE_SUBDIR sdk)
FetchContent_MakeAvailable(locus_sdk)
