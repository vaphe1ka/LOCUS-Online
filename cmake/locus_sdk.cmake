include(FetchContent)
# Set FETCHCONTENT_SOURCE_DIR_LOCUS_SDK to an absolute LOCUS checkout for local development.
FetchContent_Declare(locus_sdk
    GIT_REPOSITORY https://github.com/vaphe1ka/LOCUS.git
    GIT_TAG f1eb40b1db020e639b380a459a77bbb0513a0f14
    SOURCE_SUBDIR sdk)
FetchContent_MakeAvailable(locus_sdk)
