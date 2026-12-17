//go:build !windows

package native

import (
	"errors"
	"walletvault.local/tpm-helper/internal/gate"
)

// No Linux device, simulator, environment-selected transport or software fallback.
func OpenParent(namespace string, create, ecc bool) (*gate.Parent, error) {
	return nil, errors.New("TPM_NATIVE_WINDOWS_REQUIRED")
}

func Harden() error { return nil }
