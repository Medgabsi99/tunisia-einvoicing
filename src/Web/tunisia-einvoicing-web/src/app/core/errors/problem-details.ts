import { SupportedLocale } from '../i18n/translations';

export interface MappedUiError {
  readonly code: string;
  readonly message: string;
  readonly status?: number;
  readonly retryAfterSeconds?: number;
}

export interface LocalizedText {
  readonly fr: string;
  readonly en: string;
}

/**
 * Exhaustive bilingual mapping for every stable RFC 9110 ProblemDetails `code` extension
 * emitted by TunisiaEInvoicing.Api (InvoiceProblemDetailsMapper, AuthEndpoints, InvoiceEndpoints,
 * TenantProfileEndpoints, AuditEndpoints, StrictJsonBodyParser, Program.cs).
 */
export const PROBLEM_CODE_MESSAGES: Readonly<Record<string, LocalizedText>> = {
  'request.validation_failed': {
    fr: 'Certains paramètres de la requête sont invalides.',
    en: 'Some request parameters are invalid.',
  },
  'request.malformed_json': {
    fr: 'Le format JSON envoyé est invalide.',
    en: 'The submitted JSON body is malformed.',
  },
  'request.malformed_request': {
    fr: 'La requête envoyée est malformée ou invalide.',
    en: 'The submitted request payload is malformed or invalid.',
  },
  'request.unknown_property': {
    fr: 'La requête contient un champ non autorisé.',
    en: 'The request contains an unrecognized property.',
  },
  'request.invalid_id': {
    fr: 'L’identifiant fourni est invalide.',
    en: 'The supplied identifier is invalid.',
  },
  'request.invalid_idempotency_key': {
    fr: 'L’en-tête Idempotency-Key a un format invalide.',
    en: 'The Idempotency-Key header format is invalid.',
  },
  'request.payload_too_large': {
    fr: 'La taille de la requête dépasse la limite autorisée.',
    en: 'The request payload exceeds the maximum allowed size.',
  },
  'request.unsupported_media_type': {
    fr: 'Le type de contenu envoyé n’est pas pris en charge.',
    en: 'The request content type is not supported.',
  },
  'server.internal_error': {
    fr: 'Une erreur interne est survenue. Veuillez réessayer ultérieurement.',
    en: 'An unexpected internal server error occurred. Please try again later.',
  },
  'invoice.not_found': {
    fr: 'La facture demandée est introuvable ou inaccessible.',
    en: 'The requested invoice was not found.',
  },
  'invoice.not_draft': {
    fr: 'Cette opération est autorisée uniquement sur un brouillon.',
    en: 'This operation is only permitted while the invoice is in Draft status.',
  },
  'invoice.concurrency_conflict': {
    fr: 'La facture a été modifiée simultanément par une autre opération.',
    en: 'The invoice was modified concurrently by another operation.',
  },
  'invoice.precondition_required': {
    fr: 'L’en-tête de concurrence If-Match est requis pour cette modification.',
    en: 'The If-Match concurrency header is required for this update.',
  },
  'invoice.precondition_failed': {
    fr: 'Les données ont changé depuis la dernière lecture. Rechargez la page.',
    en: 'The resource changed since it was last fetched. Refresh and try again.',
  },
  'invoice.issue_date_in_future': {
    fr: 'La date d’émission dépasse la tolérance future autorisée.',
    en: 'The issue date exceeds the allowed future tolerance.',
  },
  'invoice.invalid_matricule_fiscal': {
    fr: 'Le format du matricule fiscal est invalide.',
    en: 'The Matricule Fiscal format is invalid.',
  },
  'invoice.validation_failed': {
    fr: 'La facture ne respecte pas les règles de validation métier.',
    en: 'The invoice failed domain validation rules.',
  },
  'invoice.number_sequence_overflow': {
    fr: 'La séquence annuelle de numérotation des factures a atteint son maximum.',
    en: 'The annual invoice numbering sequence has reached its limit.',
  },
  'invoice.not_issued': {
    fr: 'La facture doit être émise avant de pouvoir être signée.',
    en: 'The invoice must be in Issued status before signing.',
  },
  'invoice.not_signed': {
    fr: 'La facture doit être signée avant cette opération.',
    en: 'The invoice has not been signed yet.',
  },
  'invoice.integrity_check_failed': {
    fr: 'La vérification d’intégrité des données de la facture a échoué.',
    en: 'The invoice business content integrity verification failed.',
  },
  'invoice.not_registered': {
    fr: 'Le reçu TTN n’est disponible que pour une facture enregistrée.',
    en: 'The registration receipt is only available for Registered invoices.',
  },
  'invoice.draft_pdf_not_allowed': {
    fr: 'Le PDF n’est pas disponible tant que la facture est à l’état Brouillon.',
    en: 'PDF generation is not available while the invoice is in Draft status.',
  },
  'documents.pdf_line_limit_exceeded': {
    fr: 'Le nombre de lignes dépasse la limite autorisée pour le rendu PDF.',
    en: 'The invoice line count exceeds the PDF rendering limit.',
  },
  'tenant.profile_not_found': {
    fr: 'Le profil fournisseur du locataire n’est pas encore configuré.',
    en: 'The tenant supplier profile has not been configured yet.',
  },
  'tenant.supplier_profile_missing': {
    fr: 'Configurez d’abord le profil fournisseur du locataire.',
    en: 'Please configure the tenant supplier profile first.',
  },
  'tenant.matricule_locked': {
    fr: 'Le matricule fiscal est verrouillé après la première émission.',
    en: 'The tenant Matricule Fiscal is locked after the first issued invoice.',
  },
  'tenant.profile_conflict': {
    fr: 'Un conflit de création concurrente est survenu sur le profil locataire.',
    en: 'A concurrent tenant profile creation conflict occurred.',
  },
  'idempotency.in_progress': {
    fr: 'Une requête identique est déjà en cours de traitement. Réessayez dans un instant.',
    en: 'An identical request is currently in progress. Please retry shortly.',
  },
  'idempotency.key_reuse_mismatch': {
    fr: 'La clé Idempotency-Key a été réutilisée avec des paramètres différents.',
    en: 'The Idempotency-Key was reused with a different request payload.',
  },
  'tax.calculation_failed': {
    fr: 'Le calcul de la TVA ou du timbre fiscal a échoué.',
    en: 'Tax calculation failed for the supplied invoice lines or rate.',
  },
  'credit_note.exceeds_balance': {
    fr: 'Le montant de l’avoir dépasse le solde créditable restant.',
    en: 'Credit note amount exceeds the remaining creditable balance.',
  },
  'credit_note.original_is_credit_note': {
    fr: 'Un avoir ne peut pas référencer un autre avoir.',
    en: 'A credit note cannot be created against another credit note.',
  },
  'credit_note.invalid_original_status': {
    fr: 'La facture d’origine doit être émise, signée, soumise ou enregistrée.',
    en: 'The original invoice is not in a valid active state for a credit note.',
  },
  'credit_note.original_not_found': {
    fr: 'La facture d’origine est introuvable.',
    en: 'The referenced original invoice was not found.',
  },
  'credit_note.validation_failed': {
    fr: 'Les données de l’avoir sont invalides.',
    en: 'Credit note validation failed.',
  },
  'signing.key_unavailable': {
    fr: 'La clé de signature du locataire est actuellement indisponible.',
    en: 'The signing key for this tenant is currently unavailable.',
  },
  'signing.failed': {
    fr: 'La signature électronique du document a échoué.',
    en: 'Document signing failed.',
  },
  'submission.not_found': {
    fr: 'Le suivi de soumission demandé est introuvable.',
    en: 'The requested submission record was not found.',
  },
  'submission.not_signed': {
    fr: 'La facture doit être signée avant sa soumission.',
    en: 'The invoice must be signed before submission.',
  },
  'submission.already_submitted': {
    fr: 'Cette facture a déjà été soumise.',
    en: 'This invoice has already been queued or submitted.',
  },
  'submission.signer_identity_missing': {
    fr: 'L’identité du signataire est manquante sur la facture signée.',
    en: 'The signed invoice is missing persisted signer identity metadata.',
  },
  'submission.gateway_unavailable': {
    fr: 'La passerelle de soumission est temporairement indisponible.',
    en: 'The submission gateway is currently unavailable.',
  },
  'submission.not_resubmittable': {
    fr: 'Cette soumission ne peut pas être relancée car elle n’est pas en échec définitif.',
    en: 'This submission cannot be resubmitted because it is not in DeadLettered state.',
  },
  'submission.max_resubmits_exceeded': {
    fr: 'Le nombre maximal de relances manuelles a été atteint pour cette facture.',
    en: 'The maximum number of manual resubmits has been exceeded for this invoice.',
  },
  'rate_limit.exceeded': {
    fr: 'Trop de requêtes. Veuillez patienter avant de réessayer.',
    en: 'Too many requests. Please wait before trying again.',
  },
  'auth.invalid_credentials': {
    fr: 'Identifiants invalides ou compte temporairement verrouillé.',
    en: 'Invalid credentials or account temporarily locked.',
  },
  'auth.unauthorized': {
    fr: 'Votre session a expiré ou n’est pas authentifiée. Veuillez vous reconnecter.',
    en: 'Your session has expired or is unauthenticated. Please sign in again.',
  },
  'auth.forbidden': {
    fr: 'Vous n’avez pas les droits nécessaires pour effectuer cette action.',
    en: 'You do not have permission to perform this action.',
  },
  'auth.rate_limited': {
    fr: 'Trop de tentatives de connexion. Veuillez patienter avant de réessayer.',
    en: 'Too many login attempts. Please wait before trying again.',
  },
  'network.unreachable': {
    fr: 'Impossible de joindre l’API. Vérifiez votre connexion et l’état du serveur.',
    en: 'Unable to reach the API service. Check that the backend server is running.',
  },
  'client.unknown_error': {
    fr: 'Une erreur inattendue est survenue.',
    en: 'An unexpected error occurred.',
  },
};

export const CLIENT_ONLY_CODES: readonly string[] = [
  'auth.invalid_credentials',
  'auth.unauthorized',
  'auth.forbidden',
  'auth.rate_limited',
  'network.unreachable',
  'client.unknown_error',
];

export function lookupProblemMessage(code: string, locale: SupportedLocale): string {
  const entry = PROBLEM_CODE_MESSAGES[code];
  if (entry) {
    return entry[locale];
  }
  return PROBLEM_CODE_MESSAGES['client.unknown_error'][locale];
}

export function formatRateLimitMessage(
  locale: SupportedLocale,
  retryAfterSeconds: number | undefined,
  isLoginContext: boolean,
): string {
  if (typeof retryAfterSeconds === 'number' && Number.isFinite(retryAfterSeconds) && retryAfterSeconds > 0) {
    const seconds = Math.ceil(retryAfterSeconds);
    if (locale === 'fr') {
      return isLoginContext
        ? `Trop de tentatives de connexion. Veuillez réessayer dans ${seconds} seconde(s).`
        : `Trop de requêtes. Veuillez réessayer dans ${seconds} seconde(s).`;
    }

    return isLoginContext
      ? `Too many login attempts. Please retry in ${seconds} second(s).`
      : `Too many requests. Please retry in ${seconds} second(s).`;
  }

  return lookupProblemMessage(isLoginContext ? 'auth.rate_limited' : 'rate_limit.exceeded', locale);
}
