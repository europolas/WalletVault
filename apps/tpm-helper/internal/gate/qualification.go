package gate

import (
	"bytes"
	"crypto/rand"
	"fmt"

	"github.com/google/go-tpm/tpm2"
	"github.com/google/go-tpm/tpm2/transport"
)

type DA struct {
	Counter                uint32 `json:"counter"`
	Maximum                uint32 `json:"maximum"`
	RecoverySeconds        uint32 `json:"recovery_seconds"`
	LockoutRecoverySeconds uint32 `json:"lockout_recovery_seconds"`
}

func ReadDA(t transport.TPM) (*DA, error) {
	r, err := (tpm2.GetCapability{Capability: tpm2.TPMCapTPMProperties, Property: uint32(tpm2.TPMPTLockoutCounter), PropertyCount: 4}).Execute(t)
	if err != nil {
		return nil, err
	}
	props, err := r.CapabilityData.Data.TPMProperties()
	if err != nil || len(props.TPMProperty) != 4 {
		return nil, ErrInvalid
	}
	for i, p := range props.TPMProperty {
		if p.Property != tpm2.TPMPT(uint32(tpm2.TPMPTLockoutCounter)+uint32(i)) {
			return nil, ErrInvalid
		}
	}
	return &DA{props.TPMProperty[0].Value, props.TPMProperty[1].Value, props.TPMProperty[2].Value, props.TPMProperty[3].Value}, nil
}

type Qualification struct {
	Protocol                 string `json:"protocol"`
	Passed                   bool   `json:"passed"`
	Error                    string `json:"error,omitempty"`
	CleanupError             string `json:"cleanup_error,omitempty"`
	CreatedParentDeleted     bool   `json:"created_parent_deleted"`
	CorrectUnseal            bool   `json:"correct_unseal"`
	RejectedWrongAuth        bool   `json:"rejected_wrong_auth"`
	CounterIncreased         bool   `json:"counter_increased"`
	RejectedBlobMutation     bool   `json:"rejected_blob_mutation"`
	Before                   *DA    `json:"dictionary_attack_before,omitempty"`
	After                    *DA    `json:"dictionary_attack_after,omitempty"`
	FinancialKeysUsed        bool   `json:"financial_keys_used"`
	GlobalSettingsChanged    bool   `json:"global_settings_changed"`
	NativeWindows            bool   `json:"native_windows"`
	PhysicalHardwareVerified bool   `json:"physical_hardware_verified"`
}

func NewNamespace() (string, error) {
	b := make([]byte, 16)
	if _, err := rand.Read(b); err != nil {
		return "", err
	}
	b[6] = b[6]&15 | 64
	b[8] = b[8]&63 | 128
	return fmt.Sprintf("%x-%x-%x-%x-%x", b[:4], b[4:6], b[6:8], b[8:10], b[10:]), nil
}

// One explicit self-test, with random synthetic material only. The sole wrong
// attempt is skipped unless the global DA counter is zero and >=8 tries exist.
// No DA reset/setup/clear is ever performed, even after this test.
func Qualify(parent Parent) Qualification {
	r := Qualification{Protocol: "WalletVault/TPMQualification/1"}
	before, err := ReadDA(parent.TPM)
	if err != nil {
		r.Error = SafeError(err)
		return r
	}
	r.Before = before
	if before.Counter != 0 || before.Maximum < 8 || before.RecoverySeconds == 0 {
		r.Error = "TPM_SELF_TEST_REQUIRES_UNUSED_DA_BUDGET"
		return r
	}
	key := make([]byte, 32)
	auth := make([]byte, 8)
	defer Wipe(key)
	defer Wipe(auth)
	if _, err = rand.Read(key); err != nil {
		r.Error = "RANDOM_FAILED"
		return r
	}
	if _, err = rand.Read(auth); err != nil {
		r.Error = "RANDOM_FAILED"
		return r
	}
	auth[0] &= 15
	blob, err := parent.Seal(key, auth)
	if err != nil {
		r.Error = SafeError(err)
		return r
	}
	opened, err := parent.Unseal(blob, auth)
	if err != nil || !bytes.Equal(opened, key) {
		Wipe(opened)
		r.Error = "TPM_CORRECT_AUTH_FAILED"
		return r
	}
	Wipe(opened)
	r.CorrectUnseal = true
	broken := append([]byte{}, blob...)
	broken[len(broken)-3] ^= 1
	opened, err = parent.Unseal(broken, auth)
	Wipe(opened)
	if err == nil {
		r.Error = "TPM_MODIFIED_BLOB_ACCEPTED"
		return r
	}
	r.RejectedBlobMutation = true
	// Re-read immediately before the single deliberate failure, because other
	// applications may share DA. Do not proceed if someone else used a try.
	now, err := ReadDA(parent.TPM)
	if err != nil || now.Counter != 0 || now.Maximum < 8 {
		r.Error = "TPM_DA_BUDGET_CHANGED"
		return r
	}
	wrong := append([]byte{}, auth...)
	wrong[7] ^= 1
	defer Wipe(wrong)
	opened, err = parent.Unseal(blob, wrong)
	Wipe(opened)
	if SafeError(err) != "TPM_AUTH_REJECTED" {
		r.Error = "TPM_WRONG_AUTH_NOT_REJECTED_AS_EXPECTED"
		return r
	}
	r.RejectedWrongAuth = true
	r.After, err = ReadDA(parent.TPM)
	if err != nil || r.After.Counter != 1 {
		r.Error = "TPM_DA_ENFORCEMENT_NOT_CONFIRMED"
		return r
	}
	r.CounterIncreased = true
	opened, err = parent.Unseal(blob, auth)
	if err != nil || !bytes.Equal(opened, key) {
		Wipe(opened)
		r.Error = "TPM_CORRECT_AUTH_AFTER_REJECTION_FAILED"
		return r
	}
	Wipe(opened)
	r.Passed = true
	return r
}

// Application enrollment checks capabilities without consuming a bad-auth try.
// Full deliberately-wrong-auth qualification is an explicit diagnostic only.
func Preflight(parent Parent) Qualification {
	r := Qualification{Protocol: "WalletVault/TPMPreflight/1"}
	before, err := ReadDA(parent.TPM)
	if err != nil {
		r.Error = SafeError(err)
		return r
	}
	r.Before = before
	if before.Maximum < 8 || before.RecoverySeconds == 0 || before.Counter >= before.Maximum-2 {
		r.Error = "TPM_DA_BUDGET_UNAVAILABLE"
		return r
	}
	key := make([]byte, 32)
	auth := make([]byte, 8)
	defer Wipe(key)
	defer Wipe(auth)
	if _, err = rand.Read(key); err != nil {
		r.Error = "RANDOM_FAILED"
		return r
	}
	if _, err = rand.Read(auth); err != nil {
		r.Error = "RANDOM_FAILED"
		return r
	}
	auth[0] &= 15
	blob, err := parent.Seal(key, auth)
	if err != nil {
		r.Error = SafeError(err)
		return r
	}
	opened, err := parent.Unseal(blob, auth)
	if err != nil || !bytes.Equal(opened, key) {
		Wipe(opened)
		r.Error = "TPM_CORRECT_AUTH_FAILED"
		return r
	}
	Wipe(opened)
	r.CorrectUnseal = true
	r.After, err = ReadDA(parent.TPM)
	if err != nil || r.After.Counter != before.Counter {
		r.Error = "TPM_DA_STATE_CHANGED"
		return r
	}
	r.Passed = true
	return r
}
