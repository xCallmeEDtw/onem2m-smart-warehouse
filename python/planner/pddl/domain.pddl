; =====================================================================
;  Smart warehouse dispatching domain (STRIPS + typing)
;  - Fixed, hand-written domain: the LLM never generates this file.
;  - Action schemas mirror the <smd> semantic descriptors published by
;    each AGV AE (wh:hasPrecondition / wh:hasEffect).
;  - Node / AGV / cargo names are lowercase (PDDL is case-insensitive).
; =====================================================================
(define (domain warehouse)
  (:requirements :strips :typing)
  (:types agv node cargo)

  (:predicates
    (at ?r - agv ?n - node)            ; AGV position
    (connected ?a - node ?b - node)    ; topology edge (directed, both ways listed)
    (free ?n - node)                   ; no AGV / no obstacle on node
    (cargo-at ?c - cargo ?n - node)    ; cargo lying on node
    (holding ?r - agv ?c - cargo)      ; AGV carrying cargo
    (hand-empty ?r - agv)
    (can-carry ?r - agv ?c - cargo)    ; load capability vs cargo weight
    (is-slot ?n - node)                ; storage slot
    (is-dock ?n - node)                ; inbound dock (cargo pick-up point)
    (slot-empty ?n - node)
    (stored ?c - cargo ?n - node)      ; cargo placed in slot (goal predicate)
    (charger ?n - node)
    (battery-ok ?r - agv)
    (battery-low ?r - agv))

  ; normal move (battery ok, may carry cargo)
  (:action move
    :parameters (?r - agv ?from - node ?to - node)
    :precondition (and (at ?r ?from) (connected ?from ?to) (free ?to) (battery-ok ?r))
    :effect (and (at ?r ?to) (not (at ?r ?from)) (free ?from) (not (free ?to))))

  ; low-battery move: allowed (finish the current delivery / go to the charger),
  ; but a low-battery AGV can NOT pick up new cargo (see pick)
  (:action move-low
    :parameters (?r - agv ?from - node ?to - node)
    :precondition (and (at ?r ?from) (connected ?from ?to) (free ?to) (battery-low ?r))
    :effect (and (at ?r ?to) (not (at ?r ?from)) (free ?from) (not (free ?to))))

  (:action charge
    :parameters (?r - agv ?n - node)
    :precondition (and (at ?r ?n) (charger ?n) (battery-low ?r))
    :effect (and (battery-ok ?r) (not (battery-low ?r))))

  ; pick from the inbound dock
  (:action pick
    :parameters (?r - agv ?c - cargo ?n - node)
    :precondition (and (at ?r ?n) (is-dock ?n) (cargo-at ?c ?n) (hand-empty ?r) (can-carry ?r ?c) (battery-ok ?r))
    :effect (and (holding ?r ?c) (not (cargo-at ?c ?n)) (not (hand-empty ?r))))

  ; pick from a storage slot (relocation): the slot becomes empty again
  (:action pick-from-slot
    :parameters (?r - agv ?c - cargo ?n - node)
    :precondition (and (at ?r ?n) (is-slot ?n) (cargo-at ?c ?n) (hand-empty ?r) (can-carry ?r ?c) (battery-ok ?r))
    :effect (and (holding ?r ?c) (not (cargo-at ?c ?n)) (not (hand-empty ?r))
                 (slot-empty ?n) (not (stored ?c ?n))))

  (:action drop
    :parameters (?r - agv ?c - cargo ?n - node)
    :precondition (and (at ?r ?n) (holding ?r ?c) (is-slot ?n) (slot-empty ?n))
    :effect (and (cargo-at ?c ?n) (stored ?c ?n) (hand-empty ?r) (not (holding ?r ?c)) (not (slot-empty ?n))))
)
