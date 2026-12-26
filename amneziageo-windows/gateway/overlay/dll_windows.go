package wintun

import (
	"path/filepath"

	"golang.org/x/sys/windows"
)

var moduleAnchor uint16

// Resolve the same Wintun module as the tunnel beside the gateway DLL.
func newLazyDLL(name string) *windows.LazyDLL {
	var module windows.Handle
	const flags = windows.GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | windows.GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT
	if err := windows.GetModuleHandleEx(flags, &moduleAnchor, &module); err != nil {
		return windows.NewLazyDLL("")
	}

	path := make([]uint16, 32768)
	n, err := windows.GetModuleFileName(module, &path[0], uint32(len(path)))
	if err != nil || n >= uint32(len(path)) {
		return windows.NewLazyDLL("")
	}

	dir := filepath.Dir(windows.UTF16ToString(path[:n]))
	return windows.NewLazyDLL(filepath.Join(dir, name))
}
