# Mono runtime built for aarch64 Android (bionic) - the missing half of the "Mono on the 64-bit player"
# route (docs/mono-arm64.md is the Linux/glibc version; an Android app cannot dlopen a glibc build).
# The Unity Android editor image already carries the NDK this cross-compiles with; autotools are added.
FROM unityci/editor:2022.3.62f2-android-3
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      autoconf automake libtool libtool-bin bison gettext autopoint pkg-config make python3 python-is-python3 \
    && rm -rf /var/lib/apt/lists/*
ENV NDK=/opt/unity/Editor/Data/PlaybackEngines/AndroidPlayer/NDK
ENV TC=/opt/unity/Editor/Data/PlaybackEngines/AndroidPlayer/NDK/toolchains/llvm/prebuilt/linux-x86_64
WORKDIR /w
