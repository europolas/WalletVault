//go:build windows

package native

import (
	"encoding/binary"
	"errors"
	"fmt"
	"runtime"
	"unsafe"

	"github.com/google/go-tpm/tpm2"
	"github.com/google/go-tpm/tpmutil/tbs"
	"golang.org/x/sys/windows"
	"walletvault.local/tpm-helper/internal/gate"
)

func Harden() error {
	kernel := windows.NewLazySystemDLL("kernel32.dll")
	disable := kernel.NewProc("SetProcessMitigationPolicy")
	var flags uint32 = 1
	r, _, _ := disable.Call(6, uintptr(unsafe.Pointer(&flags)), 4)
	if r == 0 {
		return errors.New("process extension-point hardening failed")
	}
	return nil
}

var ncrypt = windows.NewLazySystemDLL("ncrypt.dll")
var openProvider = ncrypt.NewProc("NCryptOpenStorageProvider")
var openKey = ncrypt.NewProc("NCryptOpenKey")
var createKey = ncrypt.NewProc("NCryptCreatePersistedKey")
var setProperty = ncrypt.NewProc("NCryptSetProperty")
var getProperty = ncrypt.NewProc("NCryptGetProperty")
var finalizeKey = ncrypt.NewProc("NCryptFinalizeKey")
var freeObject = ncrypt.NewProc("NCryptFreeObject")
var deleteKey = ncrypt.NewProc("NCryptDeleteKey")

func wide(s string) *uint16 { p, _ := windows.UTF16PtrFromString(s); return p }

type statusError uint32

func (e statusError) Error() string { return fmt.Sprintf("native status 0x%08x", uint32(e)) }
func checked(code uintptr) error {
	if code != 0 {
		return statusError(code)
	}
	return nil
}
func set32(h uintptr, name string, value uint32) error {
	b := make([]byte, 4)
	binary.LittleEndian.PutUint32(b, value)
	r, _, _ := setProperty.Call(h, uintptr(unsafe.Pointer(wide(name))), uintptr(unsafe.Pointer(&b[0])), 4, 0)
	runtime.KeepAlive(b)
	return checked(r)
}
func property(h uintptr, name string, output []byte) error {
	var length uint32
	r, _, _ := getProperty.Call(h, uintptr(unsafe.Pointer(wide(name))), uintptr(unsafe.Pointer(&output[0])), uintptr(len(output)), uintptr(unsafe.Pointer(&length)), 0)
	runtime.KeepAlive(output)
	if err := checked(r); err != nil {
		return err
	}
	if int(length) != len(output) {
		return errors.New("native property size")
	}
	return nil
}

// borrowedTransport uses the provider's own TBS context. A key's virtual TPM
// handle is meaningful ONLY in that context. Never close/flush the CNG parent.
type borrowedTransport struct{ context tbs.Context }

func (t borrowedTransport) Send(command []byte) ([]byte, error) {
	response := make([]byte, 4096)
	n, err := t.context.SubmitCommand(tbs.NormalPriority, command, response)
	if err != nil {
		return nil, err
	}
	if n > uint32(len(response)) {
		return nil, errors.New("native response size")
	}
	return response[:n], nil
}

// OpenParent uses a Windows-managed per-user storage key. It does not assume
// empty owner auth, invoke CreatePrimary, install a service, or take ownership.
// Existing parent keys are never overwritten/deleted, including on failure.
func OpenParent(namespace string, create, ecc bool) (result *gate.Parent, err error) {
	stage := "validate_namespace"
	defer func() {
		if err != nil {
			var code uint32
			var tbsError tbs.Error
			if errors.As(err, &tbsError) {
				code = uint32(tbsError)
			}
			var nativeError statusError
			if errors.As(err, &nativeError) {
				code = uint32(nativeError)
			}
			err = Failure{stage, code}
		}
	}()
	if !gate.NamespaceOK(namespace) {
		return nil, gate.ErrInvalid
	}
	stage = "device_info"
	info, err := tbs.GetDeviceInfo()
	if err != nil {
		return nil, err
	}
	if info.TPMVersion != tbs.TPMVersion20 {
		return nil, errors.New("TPM20_REQUIRED")
	}
	var provider, key uintptr
	created := false
	defer func() {
		if result == nil {
			if key != 0 {
				if created {
					deleteKey.Call(key, 0x40)
				} else {
					freeObject.Call(key)
				}
			}
			if provider != 0 {
				freeObject.Call(provider)
			}
		}
	}()
	stage = "open_platform_provider"
	r, _, _ := openProvider.Call(uintptr(unsafe.Pointer(&provider)), uintptr(unsafe.Pointer(wide("Microsoft Platform Crypto Provider"))), 0)
	if err = checked(r); err != nil {
		return nil, err
	}
	prefix := "WalletVault.Short."
	if ecc {
		prefix = "WalletVault.Short.ECC."
	}
	name := wide(prefix + namespace)
	stage = "open_storage_parent"
	r, _, _ = openKey.Call(provider, uintptr(unsafe.Pointer(&key)), uintptr(unsafe.Pointer(name)), 0, 0x40)
	if r != 0 {
		// Only a missing key can trigger creation. Never overwrite any key.
		if !create || !ecc || (uint32(r) != 0x80090016 && uint32(r) != 0x80090011) {
			return nil, checked(r)
		}
		stage = "create_owned_storage_parent"
		r, _, _ = createKey.Call(provider, uintptr(unsafe.Pointer(&key)), uintptr(unsafe.Pointer(wide("ECDH_P256"))), uintptr(unsafe.Pointer(name)), 0, 0)
		if err = checked(r); err != nil {
			return nil, err
		}
		stage = "set_storage_usage"
		if err = set32(key, "PCP_KEY_USAGE_POLICY", 4); err != nil {
			return nil, err
		}
		stage = "disable_parent_export"
		if err = set32(key, "Export Policy", 0); err != nil {
			return nil, err
		}
		stage = "finalize_owned_parent"
		r, _, _ = finalizeKey.Call(key, 0x40)
		if err = checked(r); err != nil {
			return nil, err
		}
		created = true
	}
	// PCP_PLATFORMHANDLE on a provider returns its borrowed TBS context;
	// on a key it returns its virtualized TPM key handle (Google PCP adapter).
	ctxBytes := make([]byte, unsafe.Sizeof(uintptr(0)))
	stage = "borrow_provider_tbs_context"
	if err = property(provider, "PCP_PLATFORMHANDLE", ctxBytes); err != nil {
		return nil, err
	}
	var ctx uintptr
	if len(ctxBytes) == 8 {
		ctx = uintptr(binary.LittleEndian.Uint64(ctxBytes))
	} else {
		ctx = uintptr(binary.LittleEndian.Uint32(ctxBytes))
	}
	keyBytes := make([]byte, 4)
	stage = "read_parent_tpm_handle"
	if err = property(key, "PCP_PLATFORMHANDLE", keyBytes); err != nil {
		return nil, err
	}
	handle := binary.LittleEndian.Uint32(keyBytes)
	if ctx == 0 || handle == 0 {
		return nil, errors.New("native empty handle")
	}
	closed := false
	closeParent := func() error {
		if !closed {
			if key != 0 {
				freeObject.Call(key)
			}
			freeObject.Call(provider)
			closed = true
		}
		return nil
	}
	result = &gate.Parent{TPM: borrowedTransport{tbs.Context(ctx)}, Handle: tpm2.TPMHandle(handle), Namespace: namespace, ECC: ecc, Close: closeParent}
	if created {
		result.DestroyCreated = func() error {
			if closed {
				return errors.New("owned parent already closed")
			}
			original := key
			key = 0
			err := cleanupCreated(true, original,
				func() (uintptr, error) {
					var opened uintptr
					r, _, _ := openKey.Call(provider, uintptr(unsafe.Pointer(&opened)), uintptr(unsafe.Pointer(name)), 0, 0x40)
					if r != 0 {
						return 0, Failure{"cleanup_reopen_parent", uint32(r)}
					}
					return opened, nil
				},
				func(opened uintptr) error {
					r, _, _ := deleteKey.Call(opened, 0)
					if r != 0 {
						return Failure{"cleanup_delete_named_parent", uint32(r)}
					}
					return nil
				},
				func(opened uintptr) { freeObject.Call(opened) })
			if err != nil {
				return err
			}
			return closeParent()
		}
	}
	return result, nil
}
