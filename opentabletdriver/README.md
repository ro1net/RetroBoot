This is a plugin for OpenTabletDriver that outputs the tablet info to a sock. I still have yet to test this within retroboot. It worked on my Mac, though.

You will need to start a headless X framebuffer using Xvfb, and start OpenTabletDriver in it. Just something I've observed already from using OpenTabletDriver inside Retroboot.

Combined with my patches, and the official Wacom Tablet Driver 4.5.0, it should work. Heres the QEMU config I used to test this: 

```
#!/bin/bash
/Users/rol/qemu/build/qemu-system-ppc \
  -display cocoa \
  -chardev socket,id=wacom0,path=/tmp/otd-wacom.sock,server=on,wait=off \
  -device pci-ohci,id=ohci \
  -device usb-wacom-tablet,bus=ohci.0,chardev=wacom0 \
  -L pc-bios \
  -M mac99 \
  -m 512 \
  -boot c \
  -drive file=/Users/rol/Documents/ClassicMac/Mac\ OS\ 9.2.1\ \(Clean\).classic/disk.img,format=raw,media=disk \
  -g 1024x768x32 \
  -drive file=/Users/rol/Desktop/Tablet_CD.iso,format=raw,media=cdrom \
  -netdev user,id=net0 \
  -device sungem,netdev=net0 \
  -d guest_errors
```