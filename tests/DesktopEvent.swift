import AppKit

// события повторного открытия и выхода адресованы только процессу временной сборки
guard CommandLine.arguments.count == 4,
      let pid = Int32(CommandLine.arguments[1]),
      let app = NSRunningApplication(processIdentifier: pid),
      let executable = app.executableURL,
      executable.resolvingSymlinksInPath() == URL(fileURLWithPath: CommandLine.arguments[2]).resolvingSymlinksInPath(),
      app.activationPolicy == .regular else { exit(2) }

// у значка должны быть и прозрачные, и непрозрачные пиксели
let icon = executable.deletingLastPathComponent().deletingLastPathComponent()
    .appendingPathComponent("Resources/AMI-menu-bar.png")
guard let data = try? Data(contentsOf: icon), let image = NSBitmapImageRep(data: data),
      image.hasAlpha, image.pixelsWide == 36, image.pixelsHigh == 36 else { exit(4) }
let alpha = (0..<36).flatMap { y in (0..<36).compactMap { x in image.colorAt(x: x, y: y)?.alphaComponent } }
guard alpha.contains(0), alpha.contains(1) else { exit(5) }

let action: UInt32
switch CommandLine.arguments[3] {
case "reopen": action = 0x72617070 // kAEReopenApplication
case "quit": action = 0x71756974 // kAEQuitApplication
default: exit(3)
}
let event = NSAppleEventDescriptor(eventClass: 0x61657674, eventID: action,
    targetDescriptor: NSAppleEventDescriptor(processIdentifier: pid), returnID: -1, transactionID: 0)
_ = try event.sendEvent(options: [.noReply, .neverInteract], timeout: 2)
