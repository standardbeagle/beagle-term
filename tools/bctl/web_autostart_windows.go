//go:build windows

package main

import (
	"syscall"
	"unicode/utf16"
	"unsafe"
)

// The user's own Run key: no elevation, and read at every log-in. WebAutostart.RunKey in the app.
const webRunKey = `Software\Microsoft\Windows\CurrentVersion\Run`

var (
	webAdvapi32         = syscall.NewLazyDLL("advapi32.dll")
	procRegCreateKeyExW = webAdvapi32.NewProc("RegCreateKeyExW")
	procRegSetValueExW  = webAdvapi32.NewProc("RegSetValueExW")
	procRegDeleteValueW = webAdvapi32.NewProc("RegDeleteValueW")
)

func defaultAutostartStore() autostartStore { return registryAutostartStore{key: webRunKey} }

// registryAutostartStore keeps entries as REG_SZ values under HKCU\<key>.
type registryAutostartStore struct{ key string }

func (s registryAutostartStore) Where(name string) string { return `HKCU\` + s.key + `\` + name }

func (s registryAutostartStore) open(access uint32) (syscall.Handle, error) {
	sub, err := syscall.UTF16PtrFromString(s.key)
	if err != nil {
		return 0, err
	}
	var h syscall.Handle
	r, _, _ := procRegCreateKeyExW.Call(uintptr(syscall.HKEY_CURRENT_USER), uintptr(unsafe.Pointer(sub)), 0, 0, 0,
		uintptr(access), 0, uintptr(unsafe.Pointer(&h)), 0)
	if r != 0 {
		return 0, syscall.Errno(r)
	}
	return h, nil
}

func (s registryAutostartStore) Get(name string) (string, bool, error) {
	h, err := s.open(syscall.KEY_QUERY_VALUE)
	if err != nil {
		return "", false, err
	}
	defer syscall.RegCloseKey(h)
	n, err := syscall.UTF16PtrFromString(name)
	if err != nil {
		return "", false, err
	}
	var typ, size uint32
	if err := syscall.RegQueryValueEx(h, n, nil, &typ, nil, &size); err != nil {
		if err == syscall.ERROR_FILE_NOT_FOUND {
			return "", false, nil
		}
		return "", false, err
	}
	if size == 0 {
		return "", true, nil
	}
	buf := make([]uint16, (size+1)/2)
	if err := syscall.RegQueryValueEx(h, n, nil, &typ, (*byte)(unsafe.Pointer(&buf[0])), &size); err != nil {
		return "", false, err
	}
	return syscall.UTF16ToString(buf), true, nil
}

func (s registryAutostartStore) Set(name string, argv []string) error {
	h, err := s.open(syscall.KEY_SET_VALUE)
	if err != nil {
		return err
	}
	defer syscall.RegCloseKey(h)
	n, err := syscall.UTF16PtrFromString(name)
	if err != nil {
		return err
	}
	data := utf16.Encode([]rune(windowsCommandLine(argv) + "\x00"))
	r, _, _ := procRegSetValueExW.Call(uintptr(h), uintptr(unsafe.Pointer(n)), 0, syscall.REG_SZ,
		uintptr(unsafe.Pointer(&data[0])), uintptr(len(data)*2))
	if r != 0 {
		return syscall.Errno(r)
	}
	return nil
}

func (s registryAutostartStore) Delete(name string) (bool, error) {
	h, err := s.open(syscall.KEY_SET_VALUE)
	if err != nil {
		return false, err
	}
	defer syscall.RegCloseKey(h)
	n, err := syscall.UTF16PtrFromString(name)
	if err != nil {
		return false, err
	}
	r, _, _ := procRegDeleteValueW.Call(uintptr(h), uintptr(unsafe.Pointer(n)))
	switch syscall.Errno(r) {
	case 0:
		return true, nil
	case syscall.ERROR_FILE_NOT_FOUND:
		return false, nil
	default:
		return false, syscall.Errno(r)
	}
}
