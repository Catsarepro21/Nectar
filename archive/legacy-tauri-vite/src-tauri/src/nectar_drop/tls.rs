//! LocalSend v2.2 HTTPS / TLS transport using maintained `rcgen` + `rustls` (`ring`).

use crate::nectar_drop::security::{constant_time_eq, Sha256};
use rcgen::{generate_simple_self_signed, CertifiedKey};
use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
use rustls::crypto::{verify_tls12_signature, verify_tls13_signature, CryptoProvider};
use rustls::pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer, ServerName, UnixTime};
use rustls::{
    CertificateError, ClientConfig, DigitallySignedStruct, Error as TlsError, ServerConfig,
    SignatureScheme,
};
use std::sync::Arc;

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PeerAuthState {
    Unauthenticated,
    CryptographicallyVerified { cert_fingerprint: String },
}

impl PeerAuthState {
    pub fn is_authenticated(&self) -> bool {
        matches!(self, Self::CryptographicallyVerified { .. })
    }

    pub fn verified_fingerprint(&self) -> Option<&str> {
        match self {
            Self::CryptographicallyVerified { cert_fingerprint } => Some(cert_fingerprint.as_str()),
            Self::Unauthenticated => None,
        }
    }
}

pub struct TlsIdentity {
    pub fingerprint: String,
    pub server_config: Arc<ServerConfig>,
}

impl TlsIdentity {
    pub fn generate(alias: &str) -> Result<Self, String> {
        let mut sans = vec!["localhost".to_string(), "127.0.0.1".to_string()];
        let clean_host: String = alias
            .chars()
            .filter(|c| c.is_ascii_alphanumeric() || *c == '-')
            .take(48)
            .collect();
        if !clean_host.is_empty() {
            sans.push(format!("{}.local", clean_host.to_ascii_lowercase()));
        }

        let CertifiedKey { cert, key_pair } = generate_simple_self_signed(sans)
            .map_err(|e| format!("failed to generate self-signed TLS cert: {}", e))?;

        let cert_der_bytes = cert.der().to_vec();
        let fingerprint = sha256_der_hex(&cert_der_bytes);
        let cert_der = CertificateDer::from(cert_der_bytes);
        let key_der = PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(key_pair.serialize_der()));

        let provider = Arc::new(rustls::crypto::ring::default_provider());
        let server_config = ServerConfig::builder_with_provider(provider)
            .with_safe_default_protocol_versions()
            .map_err(|e| format!("failed to configure TLS versions: {}", e))?
            .with_no_client_auth()
            .with_single_cert(vec![cert_der], key_der)
            .map_err(|e| format!("failed to build TLS server config: {}", e))?;

        Ok(Self {
            fingerprint,
            server_config: Arc::new(server_config),
        })
    }
}

pub fn sha256_der_hex(der: &[u8]) -> String {
    let mut hasher = Sha256::new();
    hasher.update(der);
    hasher.finalize_hex()
}

#[derive(Debug)]
struct FingerprintCertVerifier {
    expected_fingerprint_hex: String,
    provider: Arc<CryptoProvider>,
}

impl ServerCertVerifier for FingerprintCertVerifier {
    fn verify_server_cert(
        &self,
        end_entity: &CertificateDer<'_>,
        _intermediates: &[CertificateDer<'_>],
        _server_name: &ServerName<'_>,
        _ocsp_response: &[u8],
        _now: UnixTime,
    ) -> Result<ServerCertVerified, TlsError> {
        if self.expected_fingerprint_hex.len() != 64 {
            return Err(TlsError::InvalidCertificate(CertificateError::Other(
                rustls::OtherError(Arc::new(std::io::Error::new(
                    std::io::ErrorKind::InvalidInput,
                    "expected SHA-256 certificate fingerprint must be 64 hex chars",
                ))),
            )));
        }

        let actual_hex = sha256_der_hex(end_entity.as_ref());
        if constant_time_eq(
            actual_hex.as_bytes(),
            self.expected_fingerprint_hex.as_bytes(),
        ) {
            Ok(ServerCertVerified::assertion())
        } else {
            Err(TlsError::InvalidCertificate(CertificateError::Other(
                rustls::OtherError(Arc::new(std::io::Error::new(
                    std::io::ErrorKind::PermissionDenied,
                    "peer TLS certificate SHA-256 fingerprint mismatch",
                ))),
            )))
        }
    }

    fn verify_tls12_signature(
        &self,
        message: &[u8],
        cert: &CertificateDer<'_>,
        dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, TlsError> {
        verify_tls12_signature(
            message,
            cert,
            dss,
            &self.provider.signature_verification_algorithms,
        )
    }

    fn verify_tls13_signature(
        &self,
        message: &[u8],
        cert: &CertificateDer<'_>,
        dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, TlsError> {
        verify_tls13_signature(
            message,
            cert,
            dss,
            &self.provider.signature_verification_algorithms,
        )
    }

    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        self.provider
            .signature_verification_algorithms
            .supported_schemes()
    }
}

pub fn build_pinned_client_config(expected_fingerprint: &str) -> Result<Arc<ClientConfig>, String> {
    let normalized = expected_fingerprint.trim().to_ascii_lowercase();
    if normalized.len() != 64 || !normalized.bytes().all(|b| b.is_ascii_hexdigit()) {
        return Err(
            "HTTPS peer fingerprint must be a 64-character SHA-256 hex digest".to_string(),
        );
    }

    let provider = Arc::new(rustls::crypto::ring::default_provider());
    let verifier = Arc::new(FingerprintCertVerifier {
        expected_fingerprint_hex: normalized,
        provider: Arc::clone(&provider),
    });

    let config = ClientConfig::builder_with_provider(provider)
        .with_safe_default_protocol_versions()
        .map_err(|e| format!("failed to configure TLS client versions: {}", e))?
        .dangerous()
        .with_custom_certificate_verifier(verifier)
        .with_no_client_auth();

    Ok(Arc::new(config))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn generates_valid_64_char_sha256_tls_identity() {
        let id = TlsIdentity::generate("Nectar PC").expect("tls identity");
        assert_eq!(id.fingerprint.len(), 64);
        assert!(id.fingerprint.bytes().all(|b| b.is_ascii_hexdigit()));
        assert!(build_pinned_client_config(&id.fingerprint).is_ok());
    }

    #[test]
    fn rejects_invalid_pinned_fingerprint_format() {
        assert!(build_pinned_client_config("short-fp").is_err());
        assert!(build_pinned_client_config(&"z".repeat(64)).is_err());
    }

    #[test]
    fn unauthenticated_peer_state_never_reports_authenticated() {
        assert!(!PeerAuthState::Unauthenticated.is_authenticated());
        assert_eq!(PeerAuthState::Unauthenticated.verified_fingerprint(), None);
    }
}
