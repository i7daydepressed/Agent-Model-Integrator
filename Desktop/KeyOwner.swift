import AppKit
import Foundation
import LocalAuthentication

public typealias OwnerResult = @convention(c) (Int64, Int32) -> Void
public typealias OwnerLock = @convention(c) (Int64) -> Void

private final class OwnerRequest: @unchecked Sendable {
    private let gate = NSLock()
    private let identifier: Int64
    private var callback: OwnerResult?
    private var context: LAContext?
    private var started = false

    init(_ identifier: Int64, _ callback: @escaping OwnerResult) {
        self.identifier = identifier
        self.callback = callback
    }

    // проверка запускается вне главного run loop
    func start() {
        gate.lock()
        guard !started, callback != nil else {
            gate.unlock()
            return
        }
        started = true
        gate.unlock()

        DispatchQueue.global(qos: .userInitiated).async { [self] in
            evaluate()
        }
    }

    private func evaluate() {
        let request = LAContext()
        request.touchIDAuthenticationAllowableReuseDuration = 0
        request.interactionNotAllowed = false

        gate.lock()
        guard callback != nil else {
            gate.unlock()
            request.invalidate()
            return
        }
        context = request
        gate.unlock()

        var error: NSError?
        guard request.canEvaluatePolicy(.deviceOwnerAuthentication, error: &error) else {
            finish(false)
            return
        }

        // после отмены контекст больше не может запросить подтверждение
        gate.lock()
        let pending = callback != nil
        gate.unlock()
        guard pending else {
            return
        }

        request.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: "открыть окно ключей AMI") {
            [self] success, failure in
            let confirmed = success && failure == nil
            DispatchQueue.global(qos: .userInitiated).async { [self] in
                finish(confirmed)
            }
        }
    }

    // ответ и отмена конкурируют за единственный callback
    func finish(_ confirmed: Bool) {
        gate.lock()
        let reply = callback
        callback = nil
        let request = context
        context = nil
        gate.unlock()

        request?.invalidate()
        reply?(identifier, confirmed ? 1 : 0)
    }
}

private final class SessionWatcher: NSObject {
    private let gate = NSLock()
    private let identifier: Int64
    private let callback: OwnerLock
    private let workspace: NotificationCenter
    private let distributed: DistributedNotificationCenter
    private var active = true

    init(_ identifier: Int64, _ callback: @escaping OwnerLock) {
        self.identifier = identifier
        self.callback = callback
        workspace = NSWorkspace.shared.notificationCenter
        distributed = DistributedNotificationCenter.default()
        super.init()
    }

    // наблюдение устанавливается на главном потоке Desktop
    func start() {
        let workspaceEvents: [Notification.Name] = [
            NSWorkspace.sessionDidResignActiveNotification,
            NSWorkspace.sessionDidBecomeActiveNotification,
            NSWorkspace.willSleepNotification,
            NSWorkspace.didWakeNotification,
            NSWorkspace.screensDidSleepNotification,
            NSWorkspace.screensDidWakeNotification,
            NSWorkspace.willPowerOffNotification
        ]
        for name in workspaceEvents {
            workspace.addObserver(self, selector: #selector(lockSession), name: name, object: nil)
        }

        // дополнительные уведомления экрана только закрывают доступ
        for name in ["com.apple.screenIsLocked", "com.apple.screenIsUnlocked"] {
            distributed.addObserver(self, selector: #selector(lockSession),
                                    name: Notification.Name(name), object: nil,
                                    suspensionBehavior: .deliverImmediately)
        }
    }

    @objc private func lockSession(_ notification: Notification) {
        gate.lock()
        let watching = active
        gate.unlock()

        if watching {
            callback(identifier)
        }
    }

    func stop() {
        gate.lock()
        active = false
        gate.unlock()

        workspace.removeObserver(self)
        distributed.removeObserver(self)
    }
}

@_cdecl("ami_owner_request_create")
public func ownerRequestCreate(_ identifier: Int64, _ callback: OwnerResult?) -> UnsafeMutableRawPointer? {
    guard let callback else {
        return nil
    }
    let request = OwnerRequest(identifier, callback)
    return Unmanaged.passRetained(request).toOpaque()
}

@_cdecl("ami_owner_request_start")
public func ownerRequestStart(_ handle: UnsafeMutableRawPointer) {
    Unmanaged<OwnerRequest>.fromOpaque(handle).takeUnretainedValue().start()
}

@_cdecl("ami_owner_request_cancel")
public func ownerRequestCancel(_ handle: UnsafeMutableRawPointer) {
    Unmanaged<OwnerRequest>.fromOpaque(handle).takeUnretainedValue().finish(false)
}

@_cdecl("ami_owner_request_release")
public func ownerRequestRelease(_ handle: UnsafeMutableRawPointer) {
    Unmanaged<OwnerRequest>.fromOpaque(handle).release()
}

@_cdecl("ami_owner_watch_start")
public func ownerWatchStart(_ identifier: Int64, _ callback: OwnerLock?) -> UnsafeMutableRawPointer? {
    guard Thread.isMainThread, let callback else {
        return nil
    }
    let watcher = SessionWatcher(identifier, callback)
    watcher.start()
    return Unmanaged.passRetained(watcher).toOpaque()
}

@_cdecl("ami_owner_watch_stop")
public func ownerWatchStop(_ handle: UnsafeMutableRawPointer) {
    let watcher = Unmanaged<SessionWatcher>.fromOpaque(handle).takeRetainedValue()
    watcher.stop()
}
