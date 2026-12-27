package main

/*
#include <stdlib.h>

typedef int (*protect_fn)(int);
typedef int (*owner_fn)(int, char*, int, char*, int, char*, int);

static inline int flow_owner(owner_fn owner, int network, char* source, int source_port,
	char* target, int target_port, char* name, int capacity) {
	return owner(network, source, source_port, target, target_port, name, capacity);
}

static inline int protect_socket(protect_fn protect, int fd) {
	return protect(fd);
}
*/
import "C"

import (
	"bytes"
	"context"
	"crypto/tls"
	"errors"
	"net"
	"os"
	"strconv"
	"sync"
	"sync/atomic"
	"syscall"
	"time"
	"unsafe"

	xnet "github.com/xtls/xray-core/common/net"
	"github.com/xtls/xray-core/common/session"
	"github.com/xtls/xray-core/core"
	"github.com/xtls/xray-core/features/outbound"
	_ "github.com/xtls/xray-core/main/distro/all"
	"github.com/xtls/xray-core/transport/internet"
)

type socketProtector struct {
	callback C.protect_fn
	resolver string
	owner    C.owner_fn
}

var (
	instanceMu sync.Mutex
	instance   *core.Instance
	protector  atomic.Pointer[socketProtector]
)

func init() {
	net.DefaultResolver.PreferGo = true
	net.DefaultResolver.Dial = resolveOverUnderlay
	xnet.RegisterAndroidProcessFinder(findProcess)
	if err := internet.RegisterDialerController(protectConnection); err != nil {
		panic(err)
	}
}

func protectConnection(_ string, address string, connection syscall.RawConn) error {
	host, _, err := net.SplitHostPort(address)
	if err == nil && net.ParseIP(host).IsLoopback() {
		return nil
	}

	current := protector.Load()
	if current == nil {
		return errors.New("Xray VPN is closed")
	}

	var protected bool
	if err := connection.Control(func(fd uintptr) {
		protected = C.protect_socket(current.callback, C.int(fd)) != 0
	}); err != nil {
		return err
	}
	if !protected {
		return errors.New("could not protect Xray socket")
	}
	return nil
}

//export AgXrayStart
func AgXrayStart(config, assets, dns *C.char, tunFD C.int, protect C.protect_fn, owner C.owner_fn) *C.char {
	instanceMu.Lock()
	defer instanceMu.Unlock()

	if instance != nil || tunFD < 0 || protect == nil {
		return C.CString("Xray VPN cannot start with this session")
	}
	if err := os.Setenv("XRAY_TUN_FD", strconv.Itoa(int(tunFD))); err != nil {
		return C.CString(err.Error())
	}
	if err := os.Setenv("XRAY_LOCATION_ASSET", C.GoString(assets)); err != nil {
		return C.CString(err.Error())
	}

	protector.Store(&socketProtector{callback: protect, resolver: C.GoString(dns), owner: owner})
	defer func() {
		if instance == nil {
			protector.Store(nil)
		}
	}()

	settings, err := core.LoadConfig("json", bytes.NewReader([]byte(C.GoString(config))))
	if err != nil {
		return C.CString(err.Error())
	}
	created, err := core.New(settings)
	if err != nil {
		return C.CString(err.Error())
	}
	if err := created.Start(); err != nil {
		_ = created.Close()
		return C.CString(err.Error())
	}
	instance = created
	return nil
}

func findProcess(network, source string, sourcePort uint16, target string, targetPort uint16) (int, string, string, error) {
	current := protector.Load()
	if current == nil || current.owner == nil || target == "" {
		return 0, "", "", xnet.ErrNotLocal
	}

	protocol := C.int(6)
	if network == "udp" {
		protocol = 17
	}

	from, to := C.CString(source), C.CString(target)
	defer C.free(unsafe.Pointer(from))
	defer C.free(unsafe.Pointer(to))
	const capacity = 256
	buffer := make([]byte, capacity)
	length := C.flow_owner(current.owner, protocol, from, C.int(sourcePort), to, C.int(targetPort),
		(*C.char)(unsafe.Pointer(&buffer[0])), capacity)
	if length <= 0 || length > capacity {
		return 0, "", "", xnet.ErrNotLocal
	}

	return 0, string(buffer[:int(length)]), "", nil
}

func resolveOverUnderlay(ctx context.Context, network, _ string) (net.Conn, error) {
	current := protector.Load()
	if current == nil || current.resolver == "" {
		return nil, errors.New("Xray underlay DNS is unavailable")
	}
	dialer := net.Dialer{Control: protectConnection}
	return dialer.DialContext(ctx, network, current.resolver)
}

//export AgXrayProbeTarget
func AgXrayProbeTarget(address, serverName *C.char, port C.int) C.int {
	ip := net.ParseIP(C.GoString(address))
	name := C.GoString(serverName)
	if ip == nil || name == "" || port < 1 || port > 65535 {
		return 0
	}

	instanceMu.Lock()
	running := instance
	instanceMu.Unlock()
	if running == nil {
		return 0
	}

	manager, ok := running.GetFeature(outbound.ManagerType()).(outbound.Manager)
	if !ok {
		return 0
	}
	primary := manager.GetDefaultHandler()
	if primary == nil || primary.Tag() == "" {
		return 0
	}

	ctx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
	defer cancel()
	ctx = session.SetForcedOutboundTagToContext(ctx, primary.Tag())
	destination := xnet.TCPDestination(xnet.IPAddress(ip), xnet.Port(port))
	connection, err := core.Dial(ctx, running, destination)
	if err != nil {
		return 0
	}
	defer connection.Close()
	stop := context.AfterFunc(ctx, func() { _ = connection.Close() })
	defer stop()

	secure := tls.Client(connection, &tls.Config{ServerName: name})
	if err := secure.HandshakeContext(ctx); err != nil {
		return 0
	}
	return 1
}

//export AgXrayStop
func AgXrayStop() {
	instanceMu.Lock()
	defer instanceMu.Unlock()
	protector.Store(nil)
	if instance != nil {
		_ = instance.Close()
		instance = nil
	}
}

//export AgXrayFree
func AgXrayFree(message *C.char) {
	C.free(unsafe.Pointer(message))
}

func main() {}
