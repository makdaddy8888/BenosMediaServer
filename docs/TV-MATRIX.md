# Samsung TV capability matrix

The custom Tizen app must run on both televisions. The bedroom set is the compatibility floor.

## Bedroom

- Model: QA65Q70TAWXXY
- Size / type: 65 inch Q70T QLED 4K
- Year: 2020
- Region: Australia
- Firmware reported: T-NKMUABC-2730.0
- Latest public firmware at review: T-NKMUABC 2743.0
- Developer group: 20TV_PREMIUM
- Platform: Tizen 5.5
- OS upgrade to a later Tizen generation: no
- HDR: HDR10, HDR10+, HLG
- Dolby Vision: no
- DTS: no
- App install: custom / sideload. Current third-party store clients that require Tizen 6.0+ do not apply.

## Lounge

- Model: QA83S90FAEXXY
- Size / type: 83 inch S90F OLED 4K
- Year: 2025
- Region: Australia
- Firmware reported: T-RSMFUABC-0100-2104-1
- Developer group: 25TV_PREMIUM3
- Platform: Tizen 9.0
- Panel: WOLED on this Australian 83 inch model
- HDR: HDR10, HDR10+, HLG
- Dolby Vision: no
- Dolby Atmos: yes
- DTS: no
- WMV / VC-1 / WMA: no on 2025 models

## Shared app rules

- Minimum SDK: Tizen TV Extension 5.5
- UI canvas: 1920x1080
- Playback API: AVPlay
- Navigation: remote directional keys and visible focus
- Detect the model at runtime with ProductInfo rather than shipping two apps
- Confirm HEVC Main10 / HDR10 on the lounge TV during the AVPlay spike
- Test Direct Play over both Wi-Fi 5 and wired Ethernet

Tizen work starts only after a playback spike on both sets.
