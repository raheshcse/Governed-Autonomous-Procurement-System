import type { OrderStatus } from './orders';

// These types mirror the backend DTOs in Procurement.Api/Catalogue/CatalogueDtos.cs.
// Enums are serialised as strings by the API. Money is integer cents.

export type SupplierComplianceStatus = 'Pending' | 'Approved' | 'Suspended' | 'Blocked';
export type AttributeDataType = 'Text' | 'Number' | 'YesNo' | 'Choice';

export interface SupplierDto {
  id: number;
  name: string;
  complianceStatus: SupplierComplianceStatus;
  createdAtUtc: string;
  productCount: number;
}

export interface AttributeDefinitionDto {
  id: number;
  key: string;
  label: string;
  dataType: AttributeDataType;
  isRequired: boolean;
  allowedValues: string[] | null;
}

export interface CategoryDto {
  id: number;
  name: string;
  parentCategoryId: number | null;
  productCount: number;
  attributeDefinitions: AttributeDefinitionDto[];
}

export interface CategoryRefDto {
  id: number;
  name: string;
}

export interface SupplierRefDto {
  id: number;
  name: string;
  complianceStatus: SupplierComplianceStatus;
}

export type AttributeValue = string | number | boolean | null;

export interface ProductDto {
  id: number;
  sku: string;
  name: string;
  description: string;
  category: CategoryRefDto;
  supplier: SupplierRefDto;
  unitOfMeasure: string;
  unitPriceCents: number;
  currency: string;
  tracksStock: boolean;
  stockQuantity: number | null;
  isActive: boolean;
  attributes: Record<string, AttributeValue>;
  updatedAtUtc: string;
}

export interface CatalogueData {
  suppliers: SupplierDto[];
  categories: CategoryDto[];
  products: ProductDto[];
}

// ---- Phase 5: procurement agent run (mirrors Procurement.Api.Agent contracts) ----

export type RunStatus = 'ClarificationNeeded' | 'ProposalReady' | 'NoEligibleCandidates' | 'Failed' | 'Answered';
export type ValidationStatus = 'Passed' | 'Failed' | 'Unknown' | 'NotApplicable';

export interface ValidationCheck {
  code: string;
  status: ValidationStatus;
  message: string;
}

export interface NormalizedRequest {
  itemDescription: string | null;
  categoryHint: string | null;
  quantity: number | null;
  budgetCents: number | null;
  currency: string | null;
  deliveryLocation: string | null;
  deadline: string | null;
  specifications: string[];
  additionalConstraints: string[];
}

export interface MissingInformation {
  field: string;
  question: string;
}

export interface PlanStep {
  kind: string;
  description: string;
}

export interface ProposalOffer {
  productId: number;
  sku: string;
  productName: string;
  categoryName: string;
  supplierId: number;
  supplierName: string;
  supplierStatus: SupplierComplianceStatus;
  unitOfMeasure: string;
  unitPriceCents: number;
  currency: string;
  tracksStock: boolean;
  stockQuantity: number | null;
  requestedQuantity: number | null;
  subtotalCents: number | null;
  totalCents: number | null;
  passedValidation: boolean;
  checks: ValidationCheck[];
}

export interface ProcurementProposal {
  recommended: ProposalOffer;
  alternatives: ProposalOffer[];
  explanation: string;
  unknowns: string[];
}

export type OutcomeState = 'Ready' | 'CostCentreNeeded' | 'CannotProceed' | 'NotVerified' | 'Outdated';

export interface OutcomeReason {
  area: string;
  title: string;
  message: string;
}

/** Whether a recommendation can go on, why not, and what to do next. The server puts its own check into these words; the check itself is for the Auditor. */
export interface ProcurementOutcome {
  state: OutcomeState;
  title: string;
  message: string;
  reasons: OutcomeReason[];
  nextSteps: string[];
  /** Whether to offer the submission. The server checks everything again when it is sent. */
  canSubmit: boolean;
}

/** The cost centre that the recommendation was checked for. */
export interface RunCostCentre {
  code: string;
  department: string | null;
  chosenAutomatically: boolean;
}

/** The order that was made from a saved recommendation, with its status at the time of reading. */
export interface SubmittedOrder {
  id: number;
  orderNumber: string;
  status: OrderStatus;
  submittedAtUtc: string | null;
}

export interface ProcurementRunResponse {
  runId: string;
  conversationId: string;
  status: RunStatus;
  message: string;
  originalRequest: string;
  industryCode: string;
  industryName: string;
  normalizedRequest: NormalizedRequest | null;
  missingInformation: MissingInformation[];
  plan: { steps: PlanStep[] } | null;
  proposal: ProcurementProposal | null;
  rejectedCandidates: ProposalOffer[];
  assumptions: string[];
  warnings: string[];
  purchaseOrderCreated: boolean;
  notice: string;
  /** Null when there is nothing to decide about: a question, an answer, or a recommendation that has an order. */
  outcome?: ProcurementOutcome | null;
  /** Set when the server saved this recommendation, so that the requester can submit it as an order. */
  recommendationId?: string | null;
  costCentre?: RunCostCentre | null;
  /** Set by the server when this recommendation was already submitted. It can then not be submitted again. */
  submittedOrder?: SubmittedOrder | null;
}

/** One recorded governance condition. Only the Auditor gets these. */
export interface GovernanceCondition {
  code: string;
  passed: boolean;
  outcome: string;
  findings: string[];
  /** Order checks only: the headroom ratio that was computed, and the value it had to be greater than. */
  gamma?: number | null;
  requiredGamma?: number | null;
}

export interface ProcurementRunRequest {
  message: string;
  industryCode: string;
  conversationId?: string;
  clientMessageId?: string;
  /** Whose budget would pay. Without it, no budget can be checked. */
  costCentreCode?: string;
}
