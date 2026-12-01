// Package an app into a real UDZO/HFS+ disk image from any host OS.
// Mach-O files explicitly get POSIX executable bits even when the host is Windows.
package main

import (
 "bytes"
 "encoding/binary"
 "fmt"
 "os"
 "path/filepath"
 "time"

 "github.com/leaanthony/dmg/dsstore"
 "github.com/leaanthony/dmg/hfsplus"
 "github.com/leaanthony/dmg/icns"
 "github.com/leaanthony/dmg/udif"
)

func main() {
 if len(os.Args) == 4 && os.Args[1] == "--icon" {
  if err := icns.EncodeFile(os.Args[3], os.Args[2]); err != nil { fail(err) }
  return
 }
 if len(os.Args) != 4 { fail(fmt.Errorf("usage: dmg-pack Mint.app output.dmg icon.png; or --icon icon.png output.icns")) }
 iconPath := filepath.Join(os.Args[1], "Contents", "Resources", "Mint.icns")
 // Never mutate a signed bundle during image creation.
 if _, err := os.Stat(iconPath); err != nil { fail(fmt.Errorf("application icon must be generated before signing: %w", err)) }
 app, err := tree(os.Args[1]); if err != nil { fail(err) }; app.Name = "Mint.app"
 icon, err := os.ReadFile(iconPath); if err != nil { fail(err) }
 store := dsstore.New()
 store.SetViewStyle(dsstore.ViewIcon)
 store.SetWindowSettings(dsstore.WindowSettings{Top: 160, Left: 160, Bottom: 530, Right: 800})
 store.SetIconViewOptions(dsstore.IconViewOptions{IconSize: 112, TextSize: 13, GridSpace: 100, LabelOnBottom: true, ShowIconPreview: true, BackgroundType: dsstore.BackgroundColor, BackgroundRed: 0.94, BackgroundGreen: 0.97, BackgroundBlue: 0.95})
 store.SetIconPosition("Mint.app", 180, 160)
 store.SetIconPosition("Applications", 460, 160)
 store.SetIconPosition("Read Me.txt", 320, 290)
 var ds bytes.Buffer
 if err := store.WriteTo(&ds); err != nil { fail(err) }
 readme := []byte("Mint - macOS Apple Silicon\n\nDrag Mint.app into Applications, then launch Mint from Applications.\n\nmacOS 11 or later, M-series Apple Silicon only. No .NET installation required.\n\nClipboard 2FA, always-on-top, mini window, plaintext fields, independent copy.\nControl + Option + Space: show/hide. Control + Option + C: copy code.\nClose hides to the menu bar by default. Use the menu bar or Dock to restore.\nQuit using the menu bar or Command + Q.\n\nThis build is ad-hoc signed, not Developer ID signed or notarized.\n\nAll account data stays in memory. Settings contain preferences only.\n")
 volume := &hfsplus.Volume{Name: "Mint Apple Silicon", CreatedAt: time.Now(), RootFinderFlags: 0x0400, Children: []*hfsplus.Entry{
  app,
  {Name: "Applications", Kind: hfsplus.KindSymlink, Target: "/Applications", Mode: 0755},
  {Name: "Read Me.txt", Kind: hfsplus.KindFile, Data: readme, Mode: 0644},
  {Name: ".VolumeIcon.icns", Kind: hfsplus.KindFile, Data: icon, Mode: 0644},
  {Name: ".DS_Store", Kind: hfsplus.KindFile, Data: ds.Bytes(), Mode: 0644},
 }}
 raw, err := hfsplus.Build(volume); if err != nil { fail(err) }
 file, err := os.Create(os.Args[2]); if err != nil { fail(err) }
 if err := udif.Build(file, raw, "whole disk (Apple_HFS : 0)"); err != nil { file.Close(); fail(err) }
 if err := file.Close(); err != nil { fail(err) }
 fmt.Println("Created UDZO/HFS+ DMG:", os.Args[2])
}

func tree(path string) (*hfsplus.Entry, error) {
 info, err := os.Lstat(path); if err != nil { return nil, err }
 entry := &hfsplus.Entry{Name: info.Name(), Mode: 0644}
 if info.Mode() & os.ModeSymlink != 0 {
  entry.Kind = hfsplus.KindSymlink; entry.Target, err = os.Readlink(path); entry.Mode = 0755; return entry, err
 }
 if info.IsDir() {
  entry.Kind = hfsplus.KindDir; entry.Mode = 0755
  children, err := os.ReadDir(path); if err != nil { return nil, err }
  for _, child := range children { e, err := tree(filepath.Join(path, child.Name())); if err != nil { return nil, err }; entry.Children = append(entry.Children, e) }
  return entry, nil
 }
 entry.Kind = hfsplus.KindFile
 entry.Data, err = os.ReadFile(path); if err != nil { return nil, err }
 if len(entry.Data) >= 4 {
  magic := binary.BigEndian.Uint32(entry.Data[:4])
  if magic == 0xcffaedfe || magic == 0xfeedfacf || magic == 0xcafebabe || magic == 0xbebafeca { entry.Mode = 0755 }
 }
 return entry, nil
}
func fail(err error) { fmt.Fprintln(os.Stderr, err); os.Exit(1) }
