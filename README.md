# ChaosFramework.Video.VLC

Provides `VideoTexture` for video playback in [ChaosFramework.Graphics.OpenGL].

## Runtime Requirements

### Windows

none

### Linux

Install `vlc-plugin-base` through your distribution's package manager, e.g.
``` sh
sudo apt install vlc-plugin-base
```

Additionally you'll need the `libvlc` runtime and `libvlccore`, e.g.
``` sh
sudo apt install libvlc5 libvlccore9
```

Exact versions may differ per distribution.
Alternatively you'll get them by installing `libvlc-dev` (see below).

## Build Requirements

### Windows

The dependencies come bundled with `LibVLCSharp.Windows` and get deployed into the output directory on build.

### Linux

Install `libvlc-dev` through your distribution's package manager, e.g.
``` sh
sudo apt install libvlc-dev
```

[ChaosFramework.Graphics.OpenGL]: https://github.com/ChaosFramework/ChaosFramework.Graphics.OpenGL
