import AppKit
import LocalAuthentication

private func send(_ event: String, _ fields: [String: Any] = [:]) {
    var result = fields
    result["event"] = event
    if let data = try? JSONSerialization.data(withJSONObject: result) {
        FileHandle.standardOutput.write(data + Data([10]))
    }
}

private func label(_ text: String, _ size: CGFloat = 13, bold: Bool = false) -> NSTextField {
    let view = NSTextField(labelWithString: text)
    view.font = .systemFont(ofSize: size, weight: bold ? .semibold : .regular)
    view.textColor = bold ? .labelColor : .secondaryLabelColor
    return view
}

final class PanelBackground: NSView {
    override var isOpaque: Bool { true }
    override func draw(_ dirtyRect: NSRect) {
        NSColor.windowBackgroundColor.setFill()
        dirtyRect.fill()
    }
}

final class Probe: NSObject, NSApplicationDelegate {
    private let interactive = CommandLine.arguments.contains("--show")
    private let child = Process()
    private let input = Pipe()
    private let output = Pipe()
    private let menu = NSMenu()
    private var item: NSStatusItem!
    private var window: NSWindow!
    private var keys: NSWindow?
    private var auth: LAContext?
    private var snapshot = [String: Any]()
    private var shuttingDown = false
    private let state = label("", 19, bold: true)
    private let details = label("")
    private let actions = NSStackView()
    private let note = label("", 13, bold: true)
    private let version = label("", 12)
    private let hint = label("")
    private let explanation = label("")
    private let manage = NSButton(title: "Ключи…", target: nil, action: nil)

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)
        item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        item.button?.title = "AMI · 022"
        for (title, action) in [("Открыть AMI", #selector(showWindow)), ("Выйти из AMI", #selector(quit))] {
            let entry = menu.addItem(withTitle: title, action: action, keyEquivalent: "")
            entry.target = self
        }
        item.menu = menu
        makeWindow()
        let service = Bundle.main.resourceURL!.appendingPathComponent("Service/Probe")
        child.executableURL = service
        child.arguments = Array(CommandLine.arguments.dropFirst().prefix(2))
        child.standardInput = input
        child.standardOutput = output
        child.standardError = FileHandle.nullDevice
        child.terminationHandler = { task in
            DispatchQueue.main.async { self.finished(task.terminationStatus) }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 10) {
            if self.snapshot.isEmpty && !self.shuttingDown { self.lost() }
        }
        do {
            try child.run()
        } catch {
            lost()
            return
        }
        let pipe = output.fileHandleForReading
        DispatchQueue.global().async {
            var buffer = Data()
            while true {
                let part = pipe.availableData
                if part.isEmpty { break }
                buffer.append(part)
                while let end = buffer.firstIndex(of: 10) {
                    let line = buffer[..<end]
                    if let status = try? JSONSerialization.jsonObject(with: line) as? [String: Any] {
                        DispatchQueue.main.async { self.update(status) }
                    }
                    buffer.removeSubrange(...end)
                }
            }
        }
        if !interactive {
            DispatchQueue.global().async {
                while let command = readLine() {
                    DispatchQueue.main.async { self.run(command) }
                }
                DispatchQueue.main.async { self.quit() }
            }
        }
    }

    private func makeWindow() {
        let rect = NSRect(x: 0, y: 0, width: 520, height: 392)
        window = NSWindow(contentRect: rect, styleMask: [.titled, .closable], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.title = "Agent Model Integrator   ·   Прототип 022"
        window.center()
        window.contentView = PanelBackground(frame: rect)
        let content = window.contentView!
        func place(_ view: NSView, _ x: CGFloat, _ y: CGFloat, _ w: CGFloat, _ h: CGFloat) {
            view.frame = NSRect(x: x, y: rect.height - y - h, width: w, height: h)
            content.addSubview(view)
        }
        place(state, 24, 21, 224, 27)
        place(version, 251, 27, 126, 20)
        place(details, 24, 54, 472, 21)
        manage.target = self
        manage.action = #selector(openKeys)
        place(manage, 382, 18, 119, 34)
        let rule = NSBox()
        rule.boxType = .separator
        place(rule, 24, 91, 472, 1)
        place(label("Веб-поиск через Exa", 15, bold: true), 24, 110, 472, 22)
        place(label("Внешний сервис получит текст поискового запроса."), 24, 137, 472, 21)
        actions.orientation = .vertical
        actions.alignment = .leading
        actions.distribution = .fillEqually
        actions.spacing = 8
        place(actions, 24, 166, 470, 95)
        place(explanation, 24, 269, 472, 22)
        let foot = NSBox()
        foot.boxType = .separator
        place(foot, 24, 307, 472, 1)
        place(note, 24, 323, 472, 21)
        place(hint, 24, 346, 472, 21)
    }

    private func update(_ status: [String: Any]) {
        let first = snapshot.isEmpty
        if status["state"] as? String == "changed" {
            send("status", status)
            return
        }
        snapshot = status
        let ready = status["state"] as? String == "ready"
        manage.isEnabled = ready
        version.stringValue = ready ? (status["version"] as? String ?? "") : ""
        if first {
            for model in status["models"] as? [[String: String]] ?? [] {
                let option = NSButton(checkboxWithTitle: "", target: nil, action: nil)
                option.state = .off
                option.isEnabled = false
                let name = label(model["display_name"] ?? "", 13, bold: true)
                let row = NSStackView(views: [option, name])
                row.spacing = 5
                actions.addArrangedSubview(row)
            }
        }
        note.stringValue = "Закрытие окна оставит AMI в строке меню."
        hint.stringValue = "Для остановки выберите там «Выйти из AMI»."
        state.textColor = ready ? .systemGreen : .systemOrange
        state.stringValue = ready ? "Служба работает" : "Запуск не удался"
        details.stringValue = "Тестовые ключи подключены. Выберите модель в чате."
        explanation.stringValue = "Поиск выключен. AMI пока не может подтвердить источник."
        if status["state"] as? String == "occupied" {
            state.stringValue = "Порт занят"
            details.stringValue = "Этот экземпляр не запущен. Другие программы не затронуты."
            explanation.stringValue = "Без связи со службой изменить разрешения нельзя."
            note.stringValue = "Возможно, AMI уже запущен."
            hint.stringValue = "Проверьте значок AMI в строке меню."
        } else if status["state"] as? String == "storage" {
            details.stringValue = "Пробное хранилище недоступно."
        } else if status["last"] as? String == "unavailable" {
            details.stringValue = "Имитатор недоступен. Повторите запрос позже."
        } else if status["last"] as? String == "key_unavailable" {
            details.stringValue = "Ключ недоступен. Запрос не отправлен."
        } else if status["last"] as? String == "answered" {
            details.stringValue = "Получен ответ локального имитатора."
        }
        if first { present() }
        var report = status
        report["visible"] = window.isVisible
        report["menu"] = item.menu === menu && item.button != nil
        let options = actions.arrangedSubviews.compactMap { $0.subviews.first as? NSButton }
        report["permissionsOff"] = options.count == 3 && options.allSatisfy { $0.state == .off && !$0.isEnabled }
        report["title"] = state.stringValue
        report["detail"] = details.stringValue
        send("status", report)
    }

    private func present() {
        if interactive {
            NSApp.activate(ignoringOtherApps: true)
            window.makeKeyAndOrderFront(nil)
        } else {
            window.orderFront(nil)
        }
    }

    @objc private func showWindow() {
        present()
        command("status")
    }

    @objc private func openKeys() {
        guard auth == nil, keys?.isVisible != true, manage.isEnabled else { return }
        let context = LAContext()
        let available = context.canEvaluatePolicy(.deviceOwnerAuthentication, error: nil)
        // автоматическая проба никогда не показывает системный запрос
        if !interactive { context.interactionNotAllowed = true }
        auth = context
        context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: "Открыть учебное окно «Ключи»") { ok, _ in
            DispatchQueue.main.async {
                guard self.auth === context else { return }
                self.auth = nil
                if ok && self.window.isVisible && !self.shuttingDown {
                    let rect = NSRect(x: 0, y: 0, width: 390, height: 90)
                    let panel = NSWindow(contentRect: rect, styleMask: [.titled, .closable], backing: .buffered, defer: false)
                    panel.title = "Ключи · AMI 022"
                    panel.isReleasedWhenClosed = false
                    let info = label("Макет. Только две вымышленные записи.", 14, bold: true)
                    info.frame = rect.insetBy(dx: 24, dy: 32)
                    panel.contentView?.addSubview(info)
                    panel.center()
                    panel.makeKeyAndOrderFront(nil)
                    self.keys = panel
                }
                send("authentication", ["available": available, "verified": ok, "opened": self.keys?.isVisible == true])
            }
        }
    }

    private func command(_ name: String) {
        if child.isRunning {
            do {
                try input.fileHandleForWriting.write(contentsOf: Data((name + "\n").utf8))
            } catch {
                shuttingDown = false
                lost()
            }
        }
    }

    // сценарий проходит через действия настоящего окна и меню
    private func run(_ name: String) {
        switch name {
        case "close":
            window.performClose(nil)
            send("closed", ["visible": window.isVisible])
        case "reopen": menu.performActionForItem(at: 0)
        case "quit": menu.performActionForItem(at: 1)
        case "auth": manage.performClick(nil)
        case "capture":
            let view = window.contentView!
            view.layoutSubtreeIfNeeded()
            if let image = view.bitmapImageRepForCachingDisplay(in: view.bounds) {
                view.cacheDisplay(in: view.bounds, to: image)
                let data = image.representation(using: .png, properties: [:])
                try? data?.write(to: URL(fileURLWithPath: "panel.png"))
            }
            send("capture")
        case "status", "replace", "lock": command(name)
        default: send("unknown")
        }
    }

    @objc private func quit() {
        guard !shuttingDown else { return }
        shuttingDown = true
        auth?.invalidate()
        auth = nil
        keys?.close()
        guard child.isRunning else {
            if child.processIdentifier > 0 { finished(child.terminationStatus) }
            else { NSApp.terminate(nil) }
            return
        }
        command("quit")
        DispatchQueue.main.asyncAfter(deadline: .now() + 7) {
            guard self.shuttingDown && self.child.isRunning else { return }
            self.shuttingDown = false
            self.lost()
        }
    }

    private func finished(_ code: Int32) {
        if shuttingDown {
            send("terminated", ["childExit": Int(code)])
            NSApp.terminate(nil)
        } else if code != 3 && code != 4 {
            lost()
        }
    }

    private func lost() {
        version.stringValue = ""
        state.stringValue = "Нет связи со службой"
        state.textColor = .systemOrange
        details.stringValue = "Проверьте состояние AMI перед повторным запуском."
        manage.isEnabled = false
        present()
        send("lost", ["title": state.stringValue, "visible": window.isVisible])
    }
}

let application = NSApplication.shared
let probe = Probe()
application.delegate = probe
application.run()
