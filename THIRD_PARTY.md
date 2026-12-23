# Third-party components

The MIT license in this repository applies to DeskSwitch's own code.

The native Mac 2.3 app compiles and bundles m1ddc 1.3.4 from the pinned upstream source archive below for Apple Silicon (`arm64-apple-macos13.0`). Its executable is signed locally during packaging; its license is included at `Contents/Resources/Licenses/m1ddc-LICENSE`. The app uses Apple's system frameworks and does not bundle Hammerspoon. Hammerspoon applies only to the legacy release bundle.

The pinned upstream archives verified by SHA-256 during Mac builds:

| Component | Source | SHA-256 |
|---|---|---|
| m1ddc 1.3.4 (source archive, native Mac 2.3+) | https://github.com/waydabber/m1ddc/releases/tag/v1.3.4 | `180f9d922fb41e5cf8334ab7902232110c4a31006094425393bbfbb7647d038b` |
| Hammerspoon 1.1.1 (legacy bundle) | https://github.com/Hammerspoon/hammerspoon/releases/tag/1.1.1 | `11bb1c90faf5427f37c7bd4fe7eab9774ae43e1d5cb020c5b3088dac32849efa` |
| m1ddc 1.3.4, Homebrew arm64 Sequoia bottle (legacy bundle) | https://formulae.brew.sh/formula/m1ddc | `4eb8628e29bab322d6cbc2c73a9f1de90f0cd2b0fe099ad1585fcf2eb8966809` |

Upstream license and attribution files remain inside the archives. The Mac installer copies m1ddc's LICENSE alongside its installed binary. Hammerspoon's source and license: https://github.com/Hammerspoon/hammerspoon. m1ddc's source and license: https://github.com/waydabber/m1ddc.

Protocol references for the independently implemented Windows wheel repair:

- Logitech HID++ HiRes Wheel specification: https://lekensteyn.nl/files/logitech/x2121_hires_wheel.pdf
- Solaar's feature definitions: https://github.com/pwr-Solaar/Solaar
- Windows HID and monitor APIs: https://learn.microsoft.com/windows-hardware/drivers/hid/ and https://learn.microsoft.com/windows/win32/monitor/monitor-configuration

DeskSwitch is an independent utility and is not affiliated with MSI, Logitech, NuPhy or Apple.
